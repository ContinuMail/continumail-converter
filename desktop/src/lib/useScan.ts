// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { withScanState, accountNoteText, isReadable, oldFolders } from "./folderState";
import { useCallback, useMemo, useRef, useState } from "react";
import { scan as runScan, describeProfiles, discoverProfile } from "./engine";
import { mergeProfileSources } from "./profileConfig";
import { checkSchemaVersion } from "./schema";
import { defaultOptions, type OptionsState, FLATTEN_SOURCE_ID } from "./options";
import { sortSources, type SortField, type SortDir } from "./review";
import { groupByAccount, accountKeyForRow } from "./accounts";
import type { FileStat, ProfileEntry, SourceRow, ProfileSourceRow, DiscoverWarning, DiscoverResult, OutputTarget, Account, AccountNote, DiscoveredCalendar, DiscoveredAddressBook } from "./types";
import type { ScanResult } from "./parse";
import { isDiscoveryBackedMode } from "./inputMode";
import type { InputMode } from "./inputMode";

export type FlowStage = "select" | "scanning" | "review" | "options" | "scanError" | "accounts";

// ── Pure helpers (exported for unit-testing) ─────────────────────────────────

/**
 * Given the rows + discovered accounts after a profile scan, compute:
 *   - which stage to navigate to ("accounts" if ≥2 accounts, else "review")
 *   - initial `selectedAccountKeys` (all keys when multi-account, empty otherwise)
 *   - initial `pstNames` (keyed by account key, seeded from groupByAccount defaultPstName)
 */
export function computeAccountRouting(
  rows: ProfileSourceRow[],
  accounts: Account[],
  notes: AccountNote[] = [],
): { stage: "accounts" | "review"; selectedAccountKeys: Set<string>; pstNames: Record<string, string> } {
  if (accounts.length >= 2) {
    const groups = groupByAccount(rows, accounts);
    const selectedAccountKeys = new Set(groups.map((g) => g.key));
    // The user can select them, and their note says so.
    for (const old of oldFolders(rows, notes)) selectedAccountKeys.delete(old);
    const pstNames: Record<string, string> = {};
    for (const g of groups) pstNames[g.key] = g.defaultPstName;
    return { stage: "accounts", selectedAccountKeys, pstNames };
  }
  return { stage: "review", selectedAccountKeys: new Set(), pstNames: {} };
}

/**
 * Filter profile rows to those belonging to selected accounts.
 * Only active in multi-account profile mode (inputMode === "profile" AND accounts.length >= 2).
 * Files mode and single-account mode pass through all rows unchanged.
 */
export function filterSourcesBySelection(
  rows: ProfileSourceRow[],
  selectedAccountKeys: Set<string>,
  inputMode: InputMode,
  accounts: Account[],
): ProfileSourceRow[] {
  if (!isDiscoveryBackedMode(inputMode) || accounts.length < 2) return rows;
  return rows.filter((r) => selectedAccountKeys.has(accountKeyForRow(r)));
}

// ─────────────────────────────────────────────────────────────────────────────

export interface PreConvertState {
  inputFiles: FileStat[];
  outputTarget: OutputTarget | null;
  stage: FlowStage;
  scan: ScanResult | null;
  errorMessage: string | null;
  checkedIds: Set<string>;
  skipEmpty: boolean;
  options: OptionsState;
  scanProgress: { bytes: number; totalBytes: number } | null;
  scanFileCount: number; // sources being scanned: files (.mbox mode) or discovered folders (profile mode); 0 until known
  sortBy: SortField;
  sortDir: SortDir;
  inputMode: InputMode;
  profileRoot: string | null;
  folderTreeDiscovery: DiscoverResult | null;
  folderTreeDiscovering: boolean;
  folderTreeRequestId: number;
  profileRows: ProfileSourceRow[];
  discoverWarnings: DiscoverWarning[];
  /** Profiles below the folder that the user chose, to choose from. */
  foundProfiles: ProfileEntry[];
  sourceError: string | null; // parent-owned discover-time error, shown on the Source screen
  // Account selection (multi-account profile mode)
  accounts: Account[];
  accountNotes: AccountNote[];
  selectedAccountKeys: Set<string>;
  pstNames: Record<string, string>; // per-account edited PST name, keyed by account key
  calendars: DiscoveredCalendar[];
  addressBooks: DiscoveredAddressBook[];
}

export function initialState(): PreConvertState {
  return {
    inputFiles: [],
    outputTarget: null,
    stage: "select",
    scan: null,
    errorMessage: null,
    checkedIds: new Set(),
    skipEmpty: false,
    options: defaultOptions(),
    scanProgress: null,
    scanFileCount: 0,
    sortBy: "messages",
    sortDir: "desc",
    inputMode: "profile",
    profileRoot: null,
    folderTreeDiscovery: null,
    folderTreeDiscovering: false,
    folderTreeRequestId: 0,
    profileRows: [],
    discoverWarnings: [],
    foundProfiles: [],
    sourceError: null,
    accounts: [],
    accountNotes: [],
    selectedAccountKeys: new Set(),
    pstNames: {},
    calendars: [],
    addressBooks: [],
  };
}

export function selectDiscoveryRootState(
  state: PreConvertState,
  profileRoot: string,
): PreConvertState {
  return {
    ...state,
    stage: "select",
    scan: null,
    errorMessage: null,
    checkedIds: new Set(),
    scanProgress: null,
    scanFileCount: 0,
    inputMode: "profile",
    profileRoot,
    folderTreeDiscovery: null,
    folderTreeDiscovering: false,
    profileRows: [],
    discoverWarnings: [],
    sourceError: null,
    accounts: [],
    accountNotes: [],
    selectedAccountKeys: new Set(),
    pstNames: {},
    calendars: [],
    addressBooks: [],
  };
}

/** Begin an explicit export-folder discovery without changing the visible files tab. */
export function selectFolderTreeRootState(
  state: PreConvertState,
  profileRoot: string,
  requestId = state.folderTreeRequestId + 1,
): PreConvertState {
  return {
    ...selectDiscoveryRootState(state, profileRoot),
    inputMode: "folderTree",
    folderTreeDiscovery: null,
    folderTreeDiscovering: true,
    folderTreeRequestId: requestId,
  };
}

/** For a profile that has folders, but no file with mail. */
const nothingScanned: ScanResult = { kind: "scan", totals: { messages: 0, bytes: 0, sourceBytes: 0, sources: 0 }, sources: [] };

function noMailboxMessage(discovery: DiscoverResult): string {
  const notes = (discovery.accountNotes ?? []).map(accountNoteText);
  if (notes.length > 0) return "No mail folders found. " + notes.join(" ");
  const codes = ["cache-folder", "custom-mail-location", "unreadable", "orphan-msf", "not-mbox"];
  const hint = codes.map(code => discovery.warnings.find(w => w.code === code)).find(Boolean);
  return "No mail folders found. " + (hint?.message ??
    "Check the account's Local Directory in Thunderbird and select the folder containing the mail files.");
}

/** The state after the user chose a profile, or cleared the choice. The profiles found in a folder stay only while one of them is chosen. */
export function chooseProfileState(state: PreConvertState, profileRoot: string | null): PreConvertState {
  const next = profileRoot === null ? { ...state, profileRoot: null, sourceError: null } : selectDiscoveryRootState(state, profileRoot);
  return next.foundProfiles.some((p) => p.path === profileRoot) ? next : { ...next, foundProfiles: [] };
}

/** The state when the chosen folder has several profiles in it. Only the user knows which one is meant. */
export function offerProfiles(state: PreConvertState, foundProfiles: ProfileEntry[]): PreConvertState {
  return {
    ...state, stage: "select", scanProgress: null, inputMode: "profile", profileRoot: null, folderTreeDiscovery: null, folderTreeDiscovering: false,
    foundProfiles, sourceError: "There are several profiles in this folder. Choose one of them.",
  };
}

/** Apply an async folder-tree result only when it still belongs to the active root. */
export function applyFolderTreeDiscovery(
  state: PreConvertState,
  profileRoot: string,
  requestId: number,
  discovery: DiscoverResult,
): PreConvertState {
  if (state.inputMode !== "folderTree" || state.profileRoot !== profileRoot || state.folderTreeRequestId !== requestId) return state;
  return {
    ...state,
    folderTreeDiscovery: discovery,
    folderTreeDiscovering: false,
    sourceError: discovery.sources.length === 0 ? noMailboxMessage(discovery) : null,
  };
}

export function applyFolderTreeDiscoveryError(
  state: PreConvertState,
  profileRoot: string,
  requestId: number,
  sourceError: string,
): PreConvertState {
  if (state.inputMode !== "folderTree" || state.profileRoot !== profileRoot || state.folderTreeRequestId !== requestId) return state;
  return { ...state, folderTreeDiscovery: null, folderTreeDiscovering: false, sourceError };
}

export function selectAutomaticDiscoveryRootState(
  state: PreConvertState,
  profileRoot: string,
): PreConvertState {
  if (state.inputMode !== "profile" || state.profileRoot !== null) return state;
  return selectDiscoveryRootState(state, profileRoot);
}

export function useScan() {
  const [state, setState] = useState<PreConvertState>(() => initialState());
  const folderTreeRequestId = useRef(0);

  const setInputFiles = useCallback(
    (inputFiles: FileStat[]) => setState((s) => (
      s.inputMode === "folderTree"
        ? { ...s, inputFiles, inputMode: "files", profileRoot: null, folderTreeDiscovery: null, folderTreeDiscovering: false, sourceError: null }
        : { ...s, inputFiles }
    )),
    [],
  );
  const setOutputTarget = useCallback(
    (outputTarget: OutputTarget | null) => setState((s) => ({ ...s, outputTarget })),
    [],
  );

  const setInputMode = useCallback(
    (inputMode: InputMode) => setState((s) => ({ ...s, inputMode, sourceError: null })),
    [],
  );
  const setProfileRoot = useCallback(
    (profileRoot: string | null) => setState((s) => chooseProfileState(s, profileRoot)),
    [],
  );
  const setAutomaticProfileRoot = useCallback(
    (profileRoot: string) => setState((s) => selectAutomaticDiscoveryRootState(s, profileRoot)),
    [],
  );
  const setFolderTreeRoot = useCallback((profileRoot: string) => {
    const requestId = ++folderTreeRequestId.current;
    setState((s) => selectFolderTreeRootState(s, profileRoot, requestId));
    void discoverProfile(profileRoot).then(
      async (discovery) => {
        const found = discovery.sources.length === 0 && discovery.profiles?.length ? await describeProfiles(discovery.profiles) : [];
        setState((s) => found.length > 0 && s.inputMode === "folderTree" && s.folderTreeRequestId === requestId
          ? offerProfiles(s, found) : applyFolderTreeDiscovery(s, profileRoot, requestId, discovery));
      },
      (e: unknown) => setState((s) => applyFolderTreeDiscoveryError(
        s,
        profileRoot,
        requestId,
        e instanceof Error ? e.message : String(e),
      )),
    );
  }, []);

  const continueToScan = useCallback(async () => {
    if (isDiscoveryBackedMode(state.inputMode)) {
      if (!state.profileRoot) {
        setState((s) => ({ ...s, sourceError: "Choose a Thunderbird profile or mail folder." }));
        return;
      }
      setState((s) => ({ ...s, stage: "scanning", sourceError: null, errorMessage: null, scanProgress: null, scanFileCount: 0 }));

      // Discovery failure / empty discovery is a SOURCE-selection problem → return to Source with
      // sourceError. Only a scan failure AFTER successful discovery goes to the ScanError view.
      let disc: DiscoverResult;
      if (state.inputMode === "folderTree") {
        if (state.folderTreeDiscovering || !state.folderTreeDiscovery) {
          setState((s) => ({ ...s, stage: "select", sourceError: "Choose a folder tree with mail folders first.", scanProgress: null }));
          return;
        }
        disc = state.folderTreeDiscovery;
      } else {
        try {
          disc = await discoverProfile(state.profileRoot);
        } catch (e) {
          const sourceError = e instanceof Error ? e.message : String(e);
          setState((s) => ({ ...s, stage: "select", sourceError, scanProgress: null }));
          return;
        }
      }
      if (disc.sources.length === 0) {
        const found = disc.profiles?.length ? await describeProfiles(disc.profiles) : [];
        setState((s) => found.length > 0 ? offerProfiles(s, found) : { ...s, stage: "select", sourceError: noMailboxMessage(disc), scanProgress: null });
        return;
      }

      // Discovery done: the source count is now known — surface it on the Scanning view.
      setState((s) => (s.stage === "scanning" ? { ...s, scanFileCount: disc.sources.filter((d) => isReadable(d.type)).length } : s));

      try {
        const paths = disc.sources.filter((d) => isReadable(d.type)).map((d) => d.path);
        const result = paths.length === 0 ? nothingScanned : await runScan(paths, (p) =>
          setState((s) => (s.stage === "scanning" ? { ...s, scanProgress: p } : s)),
        );
        const schemaMsg = checkSchemaVersion(result.schemaVersion);
        if (schemaMsg) console.warn(`[mail2pst] ${schemaMsg}`);
        const profileRows = mergeProfileSources(disc.sources, result);
        const { stage: nextStage, selectedAccountKeys, pstNames } = computeAccountRouting(profileRows, disc.accounts, disc.accountNotes);
        setState((s) => ({
          ...s,
          stage: nextStage,
          // It can be a profile in the folder that the user chose.
          profileRoot: disc.root || s.profileRoot,
          scan: result,
          profileRows,
          discoverWarnings: disc.warnings,
          // The other mode has no page for accounts, so there the folders themselves are left out.
          checkedIds: new Set(profileRows.filter((r) => s.inputMode !== "folderTree" || !oldFolders(profileRows, disc.accountNotes ?? []).has(accountKeyForRow(r))).map((r) => r.id)),
          skipEmpty: false,
          options: defaultOptions(),
          scanProgress: null,
          sortBy: "messages",
          sortDir: "desc",
          accounts: disc.accounts,
          accountNotes: disc.accountNotes ?? [],
          selectedAccountKeys,
          pstNames,
          calendars: disc.calendars,
          addressBooks: disc.addressBooks,
        }));
      } catch (e) {
        const errorMessage = e instanceof Error ? e.message : String(e);
        setState((s) => ({ ...s, stage: "scanError", errorMessage, scanProgress: null }));
      }
      return;
    }

    // --- file mode (unchanged) ---
    const paths = state.inputFiles.map((f) => f.path);
    if (paths.length === 0) {
      setState((s) => ({ ...s, errorMessage: "Select at least one .mbox file." }));
      return;
    }
    setState((s) => ({ ...s, stage: "scanning", sourceError: null, errorMessage: null, scanProgress: null, scanFileCount: paths.length }));
    try {
      // Guard the progress update on stage so a late/queued event after the scan
      // resolves can't leak a bar into Review or ScanError.
      const result = await runScan(paths, (p) =>
        setState((s) => (s.stage === "scanning" ? { ...s, scanProgress: p } : s)),
      );
      const schemaMsg = checkSchemaVersion(result.schemaVersion);
      if (schemaMsg) console.warn(`[mail2pst] ${schemaMsg}`);
      // Fresh selection + default options each scan.
      setState((s) => ({
        ...s,
        stage: "review",
        scan: { ...result, sources: result.sources.map(withScanState) },
        profileRows: [],
        discoverWarnings: [],
        checkedIds: new Set(result.sources.map((x) => x.id)),
        skipEmpty: false,
        options: defaultOptions(),
        scanProgress: null,
        sortBy: "messages",
        sortDir: "desc",
        calendars: [],
        addressBooks: [],
      }));
    } catch (e) {
      const errorMessage = e instanceof Error ? e.message : String(e);
      setState((s) => ({ ...s, stage: "scanError", errorMessage, scanProgress: null }));
    }
  }, [state.inputMode, state.profileRoot, state.folderTreeDiscovering, state.folderTreeDiscovery, state.inputFiles]);

  const toggleChecked = useCallback((id: string) => {
    setState((s) => {
      const next = new Set(s.checkedIds);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return { ...s, checkedIds: next };
    });
  }, []);

  const setSkipEmpty = useCallback(
    (skipEmpty: boolean) => setState((s) => ({ ...s, skipEmpty })),
    [],
  );

  const setSort = useCallback(
    (sortBy: SortField, sortDir: SortDir) => setState((s) => ({ ...s, sortBy, sortDir })),
    [],
  );

  const setOptions = useCallback(
    (patch: Partial<OptionsState>) => setState((s) => ({ ...s, options: { ...s.options, ...patch } })),
    [],
  );

  // Routes the flatten pseudo-folder rename to flattenFolderName; everything
  // else updates the per-source renames map.
  const setRename = useCallback((sourceId: string, name: string) => {
    setState((s) => {
      if (sourceId === FLATTEN_SOURCE_ID) {
        return { ...s, options: { ...s.options, flattenFolderName: name } };
      }
      return { ...s, options: { ...s.options, renames: { ...s.options.renames, [sourceId]: name } } };
    });
  }, []);

  const continueToOptions = useCallback(() => setState((s) => ({ ...s, stage: "options" })), []);
  const backToReview = useCallback(() => setState((s) => ({ ...s, stage: "review" })), []);
  const continueToReviewFromAccounts = useCallback(() => setState((s) => ({ ...s, stage: "review" })), []);
  const backToAccounts = useCallback(() => setState((s) => ({ ...s, stage: "accounts" })), []);

  const toggleAccount = useCallback((key: string) => {
    setState((s) => {
      const next = new Set(s.selectedAccountKeys);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return { ...s, selectedAccountKeys: next };
    });
  }, []);

  const setPstName = useCallback((key: string, name: string) => {
    setState((s) => ({ ...s, pstNames: { ...s.pstNames, [key]: name } }));
  }, []);

  const back = useCallback(
    () => setState((s) => ({ ...s, stage: "select", scan: null, profileRows: [], discoverWarnings: [], errorMessage: null, sourceError: null, scanProgress: null, calendars: [], addressBooks: [] })),
    [],
  );
  const resetFlow = useCallback(() => setState(initialState()), []);

  const sortedSources: SourceRow[] = useMemo(() => {
    if (isDiscoveryBackedMode(state.inputMode)) {
      const filtered = filterSourcesBySelection(state.profileRows, state.selectedAccountKeys, state.inputMode, state.accounts);
      return sortSources(filtered, state.sortBy, state.sortDir);
    }
    return state.scan ? sortSources(state.scan.sources, state.sortBy, state.sortDir) : [];
  }, [state.inputMode, state.profileRows, state.selectedAccountKeys, state.accounts, state.scan, state.sortBy, state.sortDir]);

  const pairedIds: Set<string> = useMemo(
    () => new Set(state.profileRows.filter((r) => r.msfPath).map((r) => r.id)),
    [state.profileRows],
  );

  const discoveredAccountCount = state.accounts.length;

  return {
    state,
    setInputFiles,
    setOutputTarget,
    setInputMode,
    setProfileRoot,
    setAutomaticProfileRoot,
    setFolderTreeRoot,
    continueToScan,
    toggleChecked,
    setSkipEmpty,
    setSort,
    sortedSources,
    pairedIds,
    setOptions,
    setRename,
    continueToOptions,
    backToReview,
    backToAccounts,
    continueToReviewFromAccounts,
    toggleAccount,
    setPstName,
    discoveredAccountCount,
    calendars: state.calendars,
    addressBooks: state.addressBooks,
    back,
    resetFlow,
  };
}
