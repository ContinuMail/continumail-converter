// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
import { useMemo, useState } from "react";
import { Save, X } from "lucide-react";
import { Button } from "@/components/ui/button";
import { AllCategoriesOption, CheckOption, ChoiceNote, FolderMappingNote, ToDoBarOption } from "@/components/ui/check-option";
import { HelpTip } from "@/components/ui/help-tip";
import { DeletedMailNote, DeletedMailOption } from "@/components/ui/deleted-mail-option";
import { DetachedFilesOption } from "@/components/ui/detached-files-option";
import { KeepOriginalsOption } from "@/components/ui/keep-originals-option";
import { SplitSizeControl } from "@/components/ui/split-size-control";
import { buildProfileConfig, buildProfileConfigMulti } from "@/lib/profileConfig";
import { effectiveRows, expectedTotalMessages } from "@/lib/review";
import { ConvertConfigError, deriveOutputTarget, splitPath, joinOutputPstPath } from "@/lib/convert";
import { folderStateText } from "@/lib/folderState";
import { formatBytes } from "@/lib/format";
import { openJunkHelp, pickOutputPst } from "@/lib/engine";
import { groupByAccount, sanitizePstName, accountKeyForRow } from "@/lib/accounts";
import { buildAccountPreview } from "@/lib/profilePreview";
import { alsoConvertInfo, calendarParts, keepsBook, ofSelectedAccounts } from "@/lib/alsoConvert";
import type { OptionsState } from "@/lib/options";
import type { ConversionConfig, ProfileSourceRow, OutputTarget, Account, DiscoveredCalendar, DiscoveredAddressBook } from "@/lib/types";

interface ProfileOptionsViewProps {
  rows: ProfileSourceRow[];
  outputTarget: OutputTarget | null;
  onOutputTargetChange: (target: OutputTarget | null) => void;
  profileRoot: string;
  checkedIds: Set<string>;
  skipEmpty: boolean;
  options: OptionsState;
  onSetOptions: (patch: Partial<OptionsState>) => void;
  onStart: (config: ConversionConfig, outputDir: string, expectedTotal?: number) => void;
  onBack: () => void;
  // multi-account (optional — only present in profile mode with ≥2 accounts)
  accounts?: Account[];
  selectedAccountKeys?: Set<string>;
  pstNames?: Record<string, string>;
  calendars: DiscoveredCalendar[];
  addressBooks: DiscoveredAddressBook[];
  /** The calendars that are not on this computer. */
  online?: string[];
}

export function ProfileOptionsView({
  rows, outputTarget, onOutputTargetChange, profileRoot, checkedIds, skipEmpty, options, onSetOptions, onStart, onBack,
  accounts, selectedAccountKeys, pstNames, calendars: allCalendars, addressBooks: allBooks, online = [],
}: ProfileOptionsViewProps) {
  const [startError, setStartError] = useState<string | null>(null);
  const [splitOk, setSplitOk] = useState(true);
  // Combine is a local Options-only escape hatch (resets on Back→Review by design).
  const [combine, setCombine] = useState(false);
  const [combineName, setCombineName] = useState("Mail");

  // Multi-account is determined ONLY by the discovered account count — never by
  // outputTarget.kind. Both split and combine keep outputTarget as the folder.
  const isMultiAccount = (accounts?.length ?? 0) >= 2;

  // With one account nothing can be left out.
  const { calendars, addressBooks, leftOut } = useMemo(() => {
    if (!isMultiAccount) return { calendars: allCalendars, addressBooks: allBooks, leftOut: [] };
    const selected = selectedAccountKeys ?? new Set<string>();
    const c = ofSelectedAccounts(allCalendars, accounts ?? [], selected), b = ofSelectedAccounts(allBooks, accounts ?? [], selected);
    return { calendars: c.kept, addressBooks: b.kept, leftOut: [...c.leftOut, ...b.leftOut] };
  }, [isMultiAccount, allCalendars, allBooks, accounts, selectedAccountKeys]);

  const eff = useMemo(
    () => effectiveRows(rows, checkedIds, skipEmpty) as ProfileSourceRow[],
    [rows, checkedIds, skipEmpty],
  );

  const also = useMemo(() => alsoConvertInfo(calendars, addressBooks), [calendars, addressBooks]);

  const outputPath = outputTarget?.kind === "pstFile" ? outputTarget.path : null;
  const folderDir = outputTarget?.kind === "folder" ? outputTarget.dir : null;

  const totalMessages = eff.reduce((n, r) => n + r.messages, 0);
  const totalBytes = eff.reduce((n, r) => n + r.bytes, 0);

  // Single-account / files mode: derive the header name from the chosen .pst path.
  const singlePstName = useMemo(() => {
    if (!outputPath) return "Output";
    try { return deriveOutputTarget(outputPath).pstName; } catch { return "Output"; }
  }, [outputPath]);

  const preview = useMemo(
    () =>
      isMultiAccount
        ? buildAccountPreview(eff, accounts ?? [], selectedAccountKeys ?? new Set<string>(), pstNames ?? {},
            options.folderMapping, calendars, addressBooks, options, skipEmpty)
        : { entries: [], warnings: [] },
    [isMultiAccount, eff, accounts, selectedAccountKeys, pstNames, options, calendars, addressBooks, skipEmpty],
  );
  const previewEntries = preview.entries;
  const routeWarnings = preview.warnings;

  const sanitizedCombineName = sanitizePstName(combineName);
  const combineFilename = `${sanitizedCombineName}.pst`;

  const canStart =
    splitOk &&
    (isMultiAccount
      ? folderDir !== null && (combine
          ? eff.length > 0 && sanitizedCombineName.length > 0
          : previewEntries.length > 0)
      : eff.length > 0 && outputPath !== null);

  async function onChooseOutput() {
    const path = await pickOutputPst();
    if (path) onOutputTargetChange({ kind: "pstFile", path });
  }

  function onClearOutput() {
    onOutputTargetChange(null);
  }

  function onStartClick() {
    setStartError(null);
    if (isMultiAccount) {
      if (!folderDir || outputTarget?.kind !== "folder") {
        setStartError("Choose an output folder on the Accounts step.");
        return;
      }
      const keys = selectedAccountKeys ?? new Set<string>();
      try {
        if (combine) {
          // Defensive: only convert rows of still-selected accounts (rows is already
          // selection-filtered upstream, but don't rely on that here).
          const combineRows = rows.filter((r) => keys.has(accountKeyForRow(r)));
          const path = joinOutputPstPath(folderDir, sanitizedCombineName);
          const { config, outputDir } = buildProfileConfig(combineRows, checkedIds, skipEmpty, options, path, profileRoot, calendars, addressBooks);
          onStart(config, outputDir, expectedTotalMessages(combineRows, checkedIds, skipEmpty));
        } else {
          const accs = accounts ?? [];
          const names = pstNames ?? {};
          const selectedGroups = groupByAccount(rows, accs)
            .filter((g) => keys.has(g.key))
            .map((g) => ({ key: g.key, pstName: names[g.key] ?? g.defaultPstName, rows: g.rows }));
          const { config, outputDir } = buildProfileConfigMulti({
            groups: selectedGroups, checkedIds, skipEmpty, options, target: outputTarget, profileRoot,
            calendars, addressBooks, accounts,
          });
          const splitRows = selectedGroups.flatMap((g) => g.rows);
          onStart(config, outputDir, expectedTotalMessages(splitRows, checkedIds, skipEmpty));
        }
      } catch (e) {
        setStartError(e instanceof ConvertConfigError ? e.message : "Could not start the conversion.");
      }
      return;
    }
    // Single-account / files mode: existing pstFile path.
    if (!outputPath) {
      setStartError("Choose an output .pst file first.");
      return;
    }
    try {
      const { config, outputDir } = buildProfileConfig(rows, checkedIds, skipEmpty, options, outputPath, profileRoot, calendars, addressBooks);
      onStart(config, outputDir, expectedTotalMessages(rows, checkedIds, skipEmpty));
    } catch (e) {
      setStartError(e instanceof ConvertConfigError ? e.message : "Could not start the conversion.");
    }
  }

  return (
    <div className="flex flex-1 flex-col min-h-0">
      <h1 className="text-xl font-semibold text-foreground">Options</h1>
      <p className="mt-1 text-sm text-muted-foreground">
        Choose how the discovered folders are written and how large each PST may get.
      </p>

      <div className="mt-4 flex flex-1 gap-6 overflow-hidden">
        <div className="flex w-68 shrink-0 flex-col gap-5 overflow-y-auto pr-4">
          <div>
            <div className="mb-1 text-sm font-medium text-foreground">Folder structure</div>
            <label className="flex items-center gap-2 text-sm text-foreground">
              <input type="radio" name="mapping" checked={options.folderMapping === "mirror"}
                onChange={() => onSetOptions({ folderMapping: "mirror" })} />
              Mirror the discovered folder tree
            </label>
            <label className="mt-1 flex items-center gap-2 text-sm text-foreground">
              <input type="radio" name="mapping" checked={options.folderMapping === "flatten"}
                onChange={() => onSetOptions({ folderMapping: "flatten" })} />
              Flatten into one folder
            </label>
            <FolderMappingNote />
          </div>

          <div>
            <div className="mb-1 text-sm font-medium text-foreground">Also convert</div>
            <label className="flex items-center gap-2 text-sm text-foreground">
              <input type="checkbox" checked={options.includeAppointments && !also.appointments.disabled}
                disabled={also.appointments.disabled}
                onChange={(e) => onSetOptions({ includeAppointments: e.target.checked })} />
              Calendar events
              <span className="ml-auto text-xs text-light-gray">
                {also.appointments.disabled ? "none found" : also.appointments.count.toLocaleString()}
              </span>
            </label>
            <label className="mt-1 flex items-center gap-2 text-sm text-foreground">
              <input type="checkbox" checked={options.includeTasks && !also.tasks.disabled}
                disabled={also.tasks.disabled}
                onChange={(e) => onSetOptions({ includeTasks: e.target.checked })} />
              Tasks
              <span className="ml-auto text-xs text-light-gray">
                {also.tasks.disabled ? "none found" : also.tasks.count.toLocaleString()}
              </span>
            </label>
            <label className="mt-1 flex items-center gap-2 text-sm text-foreground">
              <input type="checkbox" checked={options.includeContacts && !also.contacts.disabled}
                disabled={also.contacts.disabled}
                onChange={(e) => onSetOptions({ includeContacts: e.target.checked })} />
              Contacts
              <span className="ml-auto text-xs text-light-gray">
                {also.contacts.disabled ? "none found"
                  : also.contacts.unknown && also.contacts.count === 0 ? "found"
                  : `${also.contacts.count.toLocaleString()}${also.contacts.unknown ? "+" : ""}`}
              </span>
            </label>
            <ChoiceNote>
              Each calendar, task list and address book becomes a folder in the PST. What you clear here is not in the PST.
            </ChoiceNote>
            {online.length > 0 && (
              <p className="mt-1 text-xs text-muted-foreground">
                Not in the Thunderbird profile, so not converted: {online.join(", ")}. To include {online.length === 1 ? "it" : "them"}, turn on Offline Support in the properties of the calendar in Thunderbird and scan again.
              </p>
            )}
            {leftOut.length > 0 && (
              <p className="mt-1 text-xs text-light-gray">
                Not converted, because their account is not selected: {leftOut.join(", ")}.
              </p>
            )}
            {isMultiAccount && !combine && (
              <p className="mt-1 text-xs text-light-gray">
                Each list is written to its account's PST; local items go to Local Folders.
              </p>
            )}
          </div>

          <div>
            <div className="mb-1 flex items-center gap-1.5 text-sm font-medium text-foreground">
              Junk handling
              <HelpTip>
                <strong className="text-foreground">Thunderbird junk scores.</strong> Thunderbird's own junk filter
                scores each message for how spam-like it is, based on what you've marked as junk. That score is
                separate from which folder a message sits in, so it's <strong className="text-foreground">not</strong>{" "}
                the same as the contents of your Spam/Junk folder. This option acts on messages Thunderbird scored
                as junk, wherever they are.{" "}
                <strong className="text-foreground">"Leave in place" is recommended if unsure.</strong>
                <button
                  type="button"
                  onClick={() => void openJunkHelp()}
                  className="mt-2 block text-primary underline underline-offset-2 hover:opacity-80"
                >
                  Learn more on Mozilla Support
                </button>
              </HelpTip>
            </div>
            <label className="flex items-center gap-2 text-sm text-foreground">
              <input type="radio" name="junk" checked={options.junkHandling === "Off"}
                onChange={() => onSetOptions({ junkHandling: "Off" })} />
              Leave in place
            </label>
            <label className="mt-1 flex items-center gap-2 text-sm text-foreground">
              <input type="radio" name="junk" checked={options.junkHandling === "Category"}
                onChange={() => onSetOptions({ junkHandling: "Category" })} />
              Tag as Junk category
            </label>
            <label className="mt-1 flex items-center gap-2 text-sm text-foreground">
              <input type="radio" name="junk" checked={options.junkHandling === "Folder"}
                onChange={() => onSetOptions({ junkHandling: "Folder" })} />
              Move to Junk Email folder
            </label>
            <ChoiceNote>
              For mail that Thunderbird marked as junk, in any folder. Left in place, Outlook does not show that it is junk.
              Moving it takes it out of the folder it is in.
            </ChoiceNote>
          </div>

          <DeletedMailOption dropExpunged={options.dropExpunged} onChange={(dropExpunged) => onSetOptions({ dropExpunged })} />

          <KeepOriginalsOption checked={options.keepOriginals} onChange={(keepOriginals) => onSetOptions({ keepOriginals })} />

          <CheckOption label="Keep saved searches" checked={options.includeSavedSearches} onChange={(includeSavedSearches) => onSetOptions({ includeSavedSearches })}>
            Outlook gets a search folder where it finds the same mail. The other searches are only kept for the way back to
            Thunderbird. The PST has the search words and folder names of all of them. A clean copy has only the search
            folders that Outlook shows.
          </CheckOption>

          <ToDoBarOption checked={options.includeToDoBar} onChange={(includeToDoBar) => onSetOptions({ includeToDoBar })} />

          <AllCategoriesOption checked={options.includeAllCategories} onChange={(includeAllCategories) => onSetOptions({ includeAllCategories })} />

          <DetachedFilesOption folder={options.detachedFilesFolder} onChange={(detachedFilesFolder) => onSetOptions({ detachedFilesFolder })} />

          <div>
            <div className="mb-1 text-sm font-medium text-foreground">Split size</div>
            <SplitSizeControl
              maxSizeMB={options.maxSizeMB}
              allowOversize={options.allowOversize}
              onChange={(mb) => onSetOptions({ maxSizeMB: mb })}
              onValidityChange={setSplitOk}
            />
          </div>
        </div>

        <div className="flex flex-1 flex-col overflow-hidden">
          <div className="mb-1 text-sm font-medium text-foreground">Preview</div>
          <div className="flex-1 overflow-auto rounded-lg border border-border p-3 text-sm">
            {isMultiAccount && !combine ? (
              <div className="flex flex-col gap-3">
                {previewEntries.map((entry) => (
                  <div key={entry.key}>
                    <div className="font-semibold text-foreground">{entry.pstName}.pst</div>
                    <div className="mt-1 flex flex-col gap-1">
                      {entry.folders.map((f, i) => (
                        <div key={i} className="pl-3 text-foreground">
                          └ {f.displayName}
                          <span className="ml-2 text-light-gray">{f.missing ? "mail not converted" : `${f.messages.toLocaleString()} · ${formatBytes(f.bytes)}`}</span>
                        </div>
                      ))}
                      {entry.pim.calendars.map((name, i) => (
                        <div key={`c${i}`} className="pl-3 text-foreground">🗓 {name}</div>
                      ))}
                      {entry.pim.contacts.map((name, i) => (
                        <div key={`k${i}`} className="pl-3 text-foreground">👤 {name}</div>
                      ))}
                      {entry.isSynthetic && (
                        <div className="pl-3 text-xs text-light-gray">PIM-only PST (no mail).</div>
                      )}
                    </div>
                  </div>
                ))}
                {previewEntries.length === 0 && <div className="pl-3 text-xs text-light-gray">No folders selected.</div>}
                {routeWarnings.map((w, i) => (
                  <p key={`w${i}`} className="mt-2 text-xs text-primary">{w}</p>
                ))}
              </div>
            ) : (
              <>
                <div className="font-semibold text-foreground">{isMultiAccount ? combineFilename : `${singlePstName}.pst`}</div>
                <div className="mt-1 flex flex-col gap-1">
                  {options.folderMapping === "flatten" ? (
                    <div className="pl-3 text-foreground">└ Imported Mail
                      <span className="ml-2 text-light-gray">{totalMessages.toLocaleString()} · {formatBytes(totalBytes)}</span>
                    </div>
                  ) : eff.filter((r) => r.type !== "search").map((r) => (
                    <div key={r.id} className="pl-3 text-foreground">
                      └ {r.displayName}
                      <span className="ml-2 text-light-gray">{folderStateText(r) ? "mail not converted" : `${r.messages.toLocaleString()} · ${formatBytes(r.bytes)}`}</span>
                    </div>
                  ))}
                  {eff.length === 0 && <div className="pl-3 text-xs text-light-gray">No folders selected.</div>}
                  {calendars.filter((c) => { const p = calendarParts(c, options, skipEmpty); return p.appointments || p.tasks; }).map((c) => (
                    <div key={`c${c.storePath}${c.calId}`} className="pl-3 text-foreground">🗓 {c.displayName}</div>
                  ))}
                  {options.includeContacts && addressBooks.filter((b) => keepsBook(b, skipEmpty)).map((b) => (
                    <div key={`k${b.path}`} className="pl-3 text-foreground">👤 {b.displayName}</div>
                  ))}
                </div>
              </>
            )}
          </div>
          <div className="mt-2 rounded-lg border border-border border-l-[3px] border-l-primary bg-card px-3 py-2 text-xs text-muted-foreground">
            Carried over from Thunderbird automatically: <span className="text-foreground">read/unread, replied, forwarded, starred</span> flags and <span className="text-foreground">tags → Outlook categories</span> (folders with an <span className="text-primary">.msf</span> badge).
          </div>
        </div>
      </div>

      {isMultiAccount ? (
        <div className="mt-4">
          <div className="mb-1 text-sm font-medium text-foreground">Output</div>
          <label className="flex items-center gap-2 text-sm text-foreground">
            <input type="checkbox" checked={combine} onChange={(e) => setCombine(e.target.checked)} />
            Combine into a single PST
          </label>
          {combine && (
            <div className="mt-2 flex items-center gap-2">
              <label className="shrink-0 text-sm text-foreground">PST name:</label>
              <input
                type="text"
                value={combineName}
                onChange={(e) => setCombineName(e.target.value)}
                aria-label="Combined PST name"
                className="w-56 rounded border border-border bg-background px-2 py-1 text-sm text-foreground focus:outline-none focus:ring-1 focus:ring-primary"
              />
              <span className="text-xs text-light-gray">{combineFilename}</span>
            </div>
          )}
          <div className="mt-1.5 text-xs text-light-gray">
            {combine
              ? `One PST → ${folderDir ?? "(choose an output folder on the Accounts step)"}`
              : `${previewEntries.length} PST file${previewEntries.length === 1 ? "" : "s"} → ${folderDir ?? "(choose an output folder on the Accounts step)"}`}
          </div>
        </div>
      ) : (
        <div className="mt-4">
          <div className="mb-1 text-sm font-medium text-foreground">Output PST file</div>
          <div className="flex items-center gap-2">
            <Button variant="outline" onClick={onChooseOutput}>
              <Save /> {outputPath ? splitPath(outputPath).base : "Choose output…"}
            </Button>
            {outputPath && (
              <button
                type="button"
                onClick={onClearOutput}
                aria-label="Clear output location"
                title="Clear"
                className="shrink-0 rounded p-0.5 text-light-gray transition-colors hover:text-destructive"
              >
                <X className="size-4" />
              </button>
            )}
          </div>
          {outputPath && <div className="mt-1 text-xs text-light-gray">{splitPath(outputPath).dir}</div>}
        </div>
      )}

      {startError && <p className="mt-3 text-sm text-destructive">{startError}</p>}

      <div className="mt-4 flex items-center justify-between gap-3">
        <DeletedMailNote dropExpunged={options.dropExpunged} />
        <div className="flex shrink-0 gap-3">
          <Button variant="outline" onClick={onBack}>‹ Back</Button>
          <Button disabled={!canStart} onClick={onStartClick}>Start conversion ›</Button>
        </div>
      </div>
    </div>
  );
}
