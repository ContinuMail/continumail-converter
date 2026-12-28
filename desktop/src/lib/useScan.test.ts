// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

/**
 * Tests for the pure helpers extracted from useScan:
 *   - computeAccountRouting  (stage + seed selection/pstNames)
 *   - filterSourcesBySelection (sortedSources filtering)
 *   - selectDiscoveryRootState (folder selection transition)
 *   - selectAutomaticDiscoveryRootState (late automatic default guard)
 *
 * useScan itself has no exported reducer — these helpers are the test seam.
 */

import { describe, it, expect } from "vitest";
import {
  computeAccountRouting,
  filterSourcesBySelection,
  initialState,
  selectAutomaticDiscoveryRootState,
  selectDiscoveryRootState,
  selectFolderTreeRootState, offerProfiles, chooseProfileState,
  applyFolderTreeDiscovery,
  applyFolderTreeDiscoveryError,
} from "./useScan";
import type { PreConvertState } from "./useScan";
import type { Account, DiscoverResult, OutputTarget, ProfileSourceRow } from "./types";

const acct = (id: string, email: string | null, seg: string): Account => ({
  id,
  folderSegment: seg,
  accountPath: id,
  store: "ImapMail",
  email,
  host: seg,
  addressResolution: email ? "identity" : "not-found",
});

const row = (
  id: string,
  accountId: string | null,
  tfp: string[],
): ProfileSourceRow => ({
  id,
  path: id,
  accountId,
  targetFolderPath: tfp,
  displayName: tfp.join(" / "),
  messages: 1,
  bytes: 100,
  sourceBytes: 200,
  msfPath: null,
  warnings: 0,
  skipped: 0,
  dateFrom: null,
  dateTo: null,
});

const accounts2 = [
  acct("A", "alice@example.com", "imap.example.com"),
  acct("B", "bob@example.com", "imap2.example.com"),
];

const rows2 = [
  row("a1", "A", ["imap.example.com", "Inbox"]),
  row("a2", "A", ["imap.example.com", "Sent"]),
  row("b1", "B", ["imap2.example.com", "Inbox"]),
];

const discovery = (root: string): DiscoverResult => ({
  root,
  layout: "folder-export",
  sources: [{ path: `${root}/Inbox`, type: "mbox", targetFolderPath: ["Inbox"], displayName: "Inbox", sourceBytes: 1, msfPath: null, accountId: null }],
  warnings: [], skipped: [], pairing: { pairedMsfCount: 0, unpairedMboxCount: 1, orphanMsfCount: 0 },
  accounts: [], calendars: [], addressBooks: [],
});

// ── computeAccountRouting ─────────────────────────────────────────────────────

describe("computeAccountRouting", () => {
  it("routes to 'accounts' stage when there are ≥2 discovered accounts", () => {
    const result = computeAccountRouting(rows2, accounts2);
    expect(result.stage).toBe("accounts");
  });

  it("seeds selectedAccountKeys with ALL account keys on multi-account", () => {
    const { selectedAccountKeys } = computeAccountRouting(rows2, accounts2);
    expect(selectedAccountKeys.has("A")).toBe(true);
    expect(selectedAccountKeys.has("B")).toBe(true);
    expect(selectedAccountKeys.size).toBe(2);
  });

  it("seeds pstNames from each group's defaultPstName", () => {
    const { pstNames } = computeAccountRouting(rows2, accounts2);
    // email label used → sanitizePstName("alice@example.com") = "alice@example.com"
    expect(pstNames["A"]).toBe("alice@example.com");
    expect(pstNames["B"]).toBe("bob@example.com");
  });

  it("routes to 'review' when there is exactly 1 account", () => {
    const rows1 = [row("a1", "A", ["imap.example.com", "Inbox"])];
    const accounts1 = [acct("A", "alice@example.com", "imap.example.com")];
    const result = computeAccountRouting(rows1, accounts1);
    expect(result.stage).toBe("review");
  });

  it("routes to 'review' when there are 0 accounts (files mode fallback)", () => {
    const result = computeAccountRouting([], []);
    expect(result.stage).toBe("review");
  });

  it("returns empty selectedAccountKeys and pstNames for single-account", () => {
    const rows1 = [row("a1", "A", ["imap.example.com", "Inbox"])];
    const accounts1 = [acct("A", null, "imap.example.com")];
    const { selectedAccountKeys, pstNames } = computeAccountRouting(rows1, accounts1);
    expect(selectedAccountKeys.size).toBe(0);
    expect(Object.keys(pstNames)).toHaveLength(0);
  });
});

// ── filterSourcesBySelection ──────────────────────────────────────────────────

describe("filterSourcesBySelection", () => {
  it("returns only rows for selected accounts in multi-account profile mode", () => {
    const selected = new Set(["A"]);
    const filtered = filterSourcesBySelection(rows2, selected, "profile", accounts2);
    expect(filtered.map((r) => r.id).sort()).toEqual(["a1", "a2"]);
  });

  it("returns all rows when both accounts are selected", () => {
    const selected = new Set(["A", "B"]);
    const filtered = filterSourcesBySelection(rows2, selected, "profile", accounts2);
    expect(filtered).toHaveLength(3);
  });

  it("does NOT filter in files mode (single-account path)", () => {
    const selected = new Set(["A"]); // irrelevant for files mode
    // In files mode rows have no accountId
    const fileRows = [
      row("f1", null, ["SomeFolder"]),
      row("f2", null, ["OtherFolder"]),
    ];
    const filtered = filterSourcesBySelection(fileRows, selected, "files", []);
    expect(filtered).toHaveLength(2);
  });

  it("does NOT filter when only 1 account exists (single-account profile)", () => {
    const rows1 = [row("a1", "A", ["imap.example.com", "Inbox"])];
    const accounts1 = [acct("A", "alice@example.com", "imap.example.com")];
    const selected = new Set(["A"]);
    const filtered = filterSourcesBySelection(rows1, selected, "profile", accounts1);
    expect(filtered).toHaveLength(1);
  });

  it("filters folder-tree profile rows and keeps their nested review identities", () => {
    const filtered = filterSourcesBySelection(rows2, new Set(["A"]), "folderTree", accounts2);
    expect(filtered.map((r) => r.targetFolderPath)).toEqual([
      ["imap.example.com", "Inbox"], ["imap.example.com", "Sent"],
    ]);
  });
});

describe("selectDiscoveryRootState", () => {
  it("promotes a selected folder to discovery mode, clears stale discovery state, and preserves file/output choices", () => {
    const inputFiles = [{ path: "C:/mail/Inbox.mbox", size: 10 }];
    const outputTarget: OutputTarget = { kind: "pstFile", path: "C:/out/Mail.pst" };
    const stale: PreConvertState = {
      ...initialState(),
      inputFiles,
      outputTarget,
      scan: { kind: "scan", totals: { messages: 1, bytes: 1, sourceBytes: 1, sources: 1 }, sources: [] },
      errorMessage: "old scan error",
      checkedIds: new Set(["old"]),
      scanProgress: { bytes: 1, totalBytes: 2 },
      scanFileCount: 1,
      sourceError: "old source error",
      profileRows: [row("old", "A", ["Old"])],
      discoverWarnings: [{
        code: "old",
        path: "C:/old",
        targetFolderPath: null,
        segment: null,
        segmentIndex: null,
        relatedPaths: null,
        message: "old",
      }],
      accounts: accounts2,
      selectedAccountKeys: new Set(["A"]),
      pstNames: { A: "Old" },
      calendars: [{
        calId: "old",
        displayName: "Old",
        storeKind: "local",
        storePath: "C:/old.sqlite",
        calendarType: "calendar",
        isVisibleInThunderbird: true,
        eventCount: 1,
        taskCount: 0,
        defaultCalendarFolderPath: ["Calendar"],
        defaultTaskFolderPath: ["Tasks"],
        accountId: "A",
      }],
      addressBooks: [{
        displayName: "Old",
        path: "C:/old.sqlite",
        format: "thunderbird-sqlite",
        contactCount: 1,
        accountId: "A",
      }],
    };

    const next = selectDiscoveryRootState(stale, "C:/fixtures/tb-export");

    expect(next.inputMode).toBe("profile");
    expect(next.profileRoot).toBe("C:/fixtures/tb-export");
    expect(next.stage).toBe("select");
    expect(next.scan).toBeNull();
    expect(next.errorMessage).toBeNull();
    expect(next.sourceError).toBeNull();
    expect(next.checkedIds.size).toBe(0);
    expect(next.scanProgress).toBeNull();
    expect(next.scanFileCount).toBe(0);
    expect(next.profileRows).toEqual([]);
    expect(next.discoverWarnings).toEqual([]);
    expect(next.accounts).toEqual([]);
    expect(next.selectedAccountKeys.size).toBe(0);
    expect(next.pstNames).toEqual({});
    expect(next.calendars).toEqual([]);
    expect(next.addressBooks).toEqual([]);
    expect(next.inputFiles).toBe(inputFiles);
    expect(next.outputTarget).toBe(outputTarget);
  });
});

describe("selectAutomaticDiscoveryRootState", () => {
  it("ignores a late automatic default after the user switches from profile mode to files", () => {
    const pendingScanState: PreConvertState = {
      ...initialState(),
      inputMode: "profile",
    };
    const latestState: PreConvertState = {
      ...pendingScanState,
      inputMode: "files",
    };

    const next = selectAutomaticDiscoveryRootState(latestState, "C:/profiles/default");

    expect(next).toBe(latestState);
  });

  it("accepts an automatic default while still in profile mode with no root", () => {
    const state: PreConvertState = {
      ...initialState(),
      inputMode: "profile",
    };

    const next = selectAutomaticDiscoveryRootState(state, "C:/profiles/default");

    expect(next).not.toBe(state);
    expect(next.inputMode).toBe("profile");
    expect(next.profileRoot).toBe("C:/profiles/default");
  });

  it("ignores an automatic default when the user already selected an explicit root", () => {
    const state: PreConvertState = {
      ...initialState(),
      inputMode: "profile",
      profileRoot: "C:/profiles/explicit",
    };

    const next = selectAutomaticDiscoveryRootState(state, "C:/profiles/default");

    expect(next).toBe(state);
  });

  it("keeps automatic profile defaults profile-only after an explicit folder-tree choice", () => {
    const state = selectFolderTreeRootState(initialState(), "C:/export");

    expect(selectAutomaticDiscoveryRootState(state, "C:/profiles/default")).toBe(state);
  });
});

describe("folder-tree discovery state", () => {
  it("starts explicit folder-tree selection with a clean pending discovery while retaining file/output choices", () => {
    const inputFiles = [{ path: "C:/mail/old.mbox", size: 1 }];
    const outputTarget: OutputTarget = { kind: "pstFile", path: "C:/out/Mail.pst" };
    const state: PreConvertState = {
      ...initialState(), inputFiles, outputTarget, inputMode: "profile", profileRoot: "C:/old",
      profileRows: [row("old", null, ["Old"])], sourceError: "old error", accounts: accounts2,
      folderTreeDiscovery: discovery("C:/stale"),
    };

    const next = selectFolderTreeRootState(state, "C:/export");

    expect(next.inputMode).toBe("folderTree");
    expect(next.profileRoot).toBe("C:/export");
    expect(next.folderTreeDiscovering).toBe(true);
    expect(next.folderTreeDiscovery).toBeNull();
    expect(next.profileRows).toEqual([]);
    expect(next.accounts).toEqual([]);
    expect(next.sourceError).toBeNull();
    expect(next.inputFiles).toBe(inputFiles);
    expect(next.outputTarget).toBe(outputTarget);
  });

  it("accepts only a completion for the currently selected folder tree", () => {
    const pending = selectFolderTreeRootState(initialState(), "C:/export/a");
    const accepted = applyFolderTreeDiscovery(pending, "C:/export/a", pending.folderTreeRequestId, discovery("C:/export/a"));
    expect(accepted.folderTreeDiscovering).toBe(false);
    expect(accepted.folderTreeDiscovery?.root).toBe("C:/export/a");

    const changedMode = { ...pending, inputMode: "files" as const };
    expect(applyFolderTreeDiscovery(changedMode, "C:/export/a", pending.folderTreeRequestId, discovery("C:/export/a"))).toBe(changedMode);

    const newerRoot = selectFolderTreeRootState(pending, "C:/export/b");
    expect(applyFolderTreeDiscovery(newerRoot, "C:/export/a", pending.folderTreeRequestId, discovery("C:/export/a"))).toBe(newerRoot);
  });

  it("explains why discovery found only Thunderbird indexes", () => {
    const root = "C:/export";
    const pending = selectFolderTreeRootState(initialState(), root);
    const result = discovery(root);
    result.sources = [];
    result.warnings = [{ code: "orphan-msf", path: root + "/Work.msf", targetFolderPath: null,
      segment: null, segmentIndex: null, relatedPaths: null, message: "Work.msf has no matching mailbox." }];
    const state = applyFolderTreeDiscovery(pending, root, pending.folderTreeRequestId, result);
    expect(state.sourceError).toContain("Work.msf has no matching mailbox.");
  });

  it("rejects a superseded completion when the same root is selected twice", () => {
    const first = selectFolderTreeRootState(initialState(), "C:/export/a", 10);
    const newest = selectFolderTreeRootState(first, "C:/export/a", 11);

    expect(newest.folderTreeRequestId).toBe(11);
    expect(applyFolderTreeDiscovery(newest, "C:/export/a", 10, discovery("C:/export/a"))).toBe(newest);

    const accepted = applyFolderTreeDiscovery(newest, "C:/export/a", 11, discovery("C:/export/a"));
    expect(accepted.folderTreeDiscovery?.root).toBe("C:/export/a");
  });

  it("rejects an older A completion after A-to-B-to-A selection", () => {
    const firstA = selectFolderTreeRootState(initialState(), "C:/export/a", 1);
    const b = selectFolderTreeRootState(firstA, "C:/export/b", 2);
    const newestA = selectFolderTreeRootState(b, "C:/export/a", 3);

    expect(applyFolderTreeDiscovery(newestA, "C:/export/a", 1, discovery("C:/export/a"))).toBe(newestA);
    expect(applyFolderTreeDiscovery(newestA, "C:/export/a", 3, discovery("C:/export/a")).folderTreeDiscovery?.root).toBe("C:/export/a");
  });

  it("rejects a stale same-root error while accepting the newest error", () => {
    const first = selectFolderTreeRootState(initialState(), "C:/export/a", 20);
    const newest = selectFolderTreeRootState(first, "C:/export/a", 21);

    expect(applyFolderTreeDiscoveryError(newest, "C:/export/a", 20, "old error")).toBe(newest);
    const accepted = applyFolderTreeDiscoveryError(newest, "C:/export/a", 21, "new error");
    expect(accepted.sourceError).toBe("new error");
    expect(accepted.folderTreeDiscovering).toBe(false);
  });
});

describe("moved mail and several profiles", () => {
  it("does not select an old folder whose mail was found in another place, also when it still has mail", () => {
    const rows = [row("old", "OLD", ["OLD", "Inbox"]), { ...row("new", "D:/a", ["a", "Inbox"]), messages: 5 }];
    rows[0].messages = 0;
    const found = [{ ...accounts2[0], id: "OLD" }, { ...accounts2[1], id: "D:/a" }];
    const note = { state: "moved" as const, name: "a", accountId: "OLD", place: "D:/a" };
    expect([...computeAccountRouting(rows, found, [{ ...note, result: "read" }]).selectedAccountKeys]).toEqual(["D:/a"]);
    expect([...computeAccountRouting(rows, found, [{ ...note, result: "not-found" }]).selectedAccountKeys]).toEqual(["OLD", "D:/a"]);
    rows[0].messages = 312;
    expect([...computeAccountRouting(rows, found, [{ ...note, result: "read" }]).selectedAccountKeys]).toEqual(["D:/a"]);
    // An empty new place is no reason to leave out the only mail.
    rows[1].messages = 0;
    expect([...computeAccountRouting(rows, found, [{ ...note, result: "read" }]).selectedAccountKeys]).toEqual(["OLD", "D:/a"]);
    rows[1].messages = 5;
    // Without the other place in the list, nothing may be left out.
    expect([...computeAccountRouting(rows, found, [{ ...note, result: "read", place: "D:/b" }]).selectedAccountKeys]).toEqual(["OLD", "D:/a"]);
  });

  it("offers the profiles of a chosen folder and takes none by itself", () => {
    const profile = { name: "a", path: "C:/T/a", isDefault: false, accounts: [], convertible: true };
    const state = offerProfiles(selectFolderTreeRootState(initialState(), "C:/T"), [profile]);
    expect([state.inputMode, state.profileRoot, state.foundProfiles]).toEqual(["profile", null, [profile]]);
    const chosen = chooseProfileState(state, "C:/T/a");
    expect([chosen.profileRoot, chosen.foundProfiles.length, chosen.sourceError]).toEqual(["C:/T/a", 1, null]);
    expect(chooseProfileState(chosen, "D:/other").foundProfiles).toEqual([]);
    expect(chooseProfileState(chosen, null)).toMatchObject({ profileRoot: null, foundProfiles: [] });
  });
});
