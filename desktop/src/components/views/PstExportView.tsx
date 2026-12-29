// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { useMemo, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { FileText, FolderOpen, ArrowRight } from "lucide-react";
import { Shell } from "@/components/Shell";
import { Button } from "@/components/ui/button";
import { Spinner } from "@/components/ui/spinner";
import { FolderList, IssueList, Leftovers } from "@/components/OutcomeNotes";
import { IncompleteView } from "@/components/views/IncompleteView";
import { doneHeading, FOLLOW_UP_FILE, followUpHelp, IMPORT_HELP, markAccepted, REPORT_NOTE, textReport } from "@/lib/outcome";
import { pickOutputFolder, pickPst, openFolder, cancelConvert, runEngine } from "@/lib/engine";
import {
  contentText,
  exportLine,
  finishExport,
  initialRun,
  itemsText,
  originalsText,
  signatureText,
  exportPath,
  readPreview,
  selectedItems,
  selectedTotal,
  type Preview,
  type Run,
} from "@/lib/pstExport";

export function Direction({
  reverse,
  change,
  cleanCopy,
  disabled,
}: {
  reverse: boolean;
  change: () => void;
  cleanCopy: () => void;
  disabled?: boolean;
}) {
  return (
    <div className="mb-5 flex items-center gap-4">
      <div
        role="group"
        aria-label="Conversion direction"
        className="flex self-start rounded-lg border border-border bg-muted p-1"
      >
        {["Thunderbird / mbox", "Outlook PST"].map((source, index, labels) => {
          const active = reverse === (index === 1);
          return (
            <button
              key={source}
              disabled={disabled}
              aria-pressed={active}
              onClick={active ? undefined : change}
              className={
                "flex items-center gap-2 rounded-md px-4 py-2 text-sm font-medium " +
                (active
                  ? "bg-background text-foreground shadow-sm"
                  : "text-muted-foreground hover:text-foreground")
              }
            >
              {source} <ArrowRight className="size-4" /> {labels[1 - index]}
            </button>
          );
        })}
      </div>
      <Button size="sm" variant="ghost" disabled={disabled} onClick={cleanCopy}>
        Make a clean copy of a PST…
      </Button>
    </div>
  );
}

export function ContactNotesOption({ checked, onChange }: { checked: boolean; onChange: (checked: boolean) => void }) {
  return (
    <label className="my-3 flex items-start gap-2 text-sm">
      <input type="checkbox" className="mt-1" checked={checked} onChange={(e) => onChange(e.target.checked)} />
      <span>
        Add contact details that Thunderbird does not show to the notes
        <span className="block text-xs text-muted-foreground">
          For example your own fields, categories and the private mark, one line each below your own note. A conversion back
          to Outlook takes unchanged lines out again. If you change or delete a line, Outlook does not get the old value back.
        </span>
      </span>
    </label>
  );
}

/** What the file holds is said before the export, because it can be shared or synchronised apart from the mail. */
export function FollowUpOption({ checked, onChange }: { checked: boolean; onChange: (checked: boolean) => void }) {
  return (
    <label className="my-3 flex items-start gap-2 text-sm">
      <input type="checkbox" className="mt-1" checked={checked} onChange={(e) => onChange(e.target.checked)} />
      <span>
        Save follow-up dates and reminders as tasks
        <span className="block text-xs text-muted-foreground">
          Makes the file “{FOLLOW_UP_FILE}” with the titles, flag texts and dates of flagged mail. Nothing is added to a
          calendar until you import the file. If the PST has such dates
          and you leave out the file, they are not exported and the result is held back as not complete.
        </span>
      </span>
    </label>
  );
}

export function EmptyFoldersOption({ checked, onChange }: { checked: boolean; onChange: (checked: boolean) => void }) {
  return (
    <label className="my-3 flex items-start gap-2 text-sm">
      <input type="checkbox" className="mt-1" checked={checked} onChange={(e) => onChange(e.target.checked)} />
      <span>
        Include empty folders
        <span className="block text-xs text-muted-foreground">
          Also empty address books and calendars. If you leave them out, the result says how many there were.
        </span>
      </span>
    </label>
  );
}

export function PstExportView({ back, cleanCopy }: { back: () => void; cleanCopy: () => void }) {
  const [input, setInput] = useState("");
  const [preview, setPreview] = useState<Preview>();
  const [ids, setIds] = useState(new Set<number>());
  const [parent, setParent] = useState("");
  const [empty, setEmpty] = useState(true);
  const [followUp, setFollowUp] = useState(true);
  const [inNotes, setInNotes] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [run, setRun] = useState<Run>();
  const [cancelling, setCancelling] = useState(false);
  const output = exportPath(parent, input);
  const folders = preview?.folders ?? [];
  const total = useMemo(() => selectedTotal(folders, ids), [folders, ids]);
  const items = selectedItems(folders, ids);
  const running = run?.phase === "running";

  async function choose() {
    setError("");
    setBusy(true);
    try {
      const path = await pickPst();
      if (!path) return;
      setInput(path);
      setPreview(undefined);
      const data = readPreview(await invoke<string>("preview_pst", { input: path }));
      setPreview(data);
      setIds(new Set(data.folders.map((f) => f.id)));
    } catch (e) {
      setError(String(e));
    } finally {
      setBusy(false);
    }
  }

  async function start() {
    if (!preview || !output || !ids.size || busy) return;
    setBusy(true);
    setCancelling(false);
    setError("");
    let current = initialRun;
    try {
      setRun(initialRun);
      const code = await runEngine({
        config: { stamp: preview.stamp, ids: [...ids] },
        outputDir: output,
        exportInput: input,
        includeEmpty: empty,
        followUpCalendar: followUp,
        contactValuesInNotes: inNotes,
      }, {
        line: (line) => {
          current = exportLine(current, line);
          if (current.phase === "running") setRun(current);
        },
        problem: setError,
        started: () => setBusy(false),
      });
      setError("");
      setRun(finishExport(current, code, output));
    } catch (e) {
      setRun({ ...current, phase: "error", error: String(e) });
    } finally {
      setBusy(false);
    }
  }

  const reset = () => {
    setRun(undefined);
    setInput("");
    setPreview(undefined);
    setParent("");
    setEmpty(true);
    setFollowUp(true);
    setInNotes(true);
    setError("");
  };

  return (
    <Shell
      steps={["Source", "Folders", "Export", "Result"]}
      currentStep={run ? (running ? 2 : 3) : preview ? 1 : 0}
    >
      {!run && (
        <>
          <Direction reverse disabled={busy} change={back} cleanCopy={cleanCopy} />
          <h1 className="text-xl font-semibold">Export Outlook to Thunderbird</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            Close Outlook and choose your PST file. Outlook usually keeps it in Documents, in the folder “Outlook Files”. It is only read, never changed.
            Mail, contacts, calendars and tasks are exported.
          </p>
          <div className="my-4 flex items-center gap-3">
            <Button variant="outline" disabled={busy} onClick={choose}>
              <FileText />
              Choose PST…
            </Button>
            {busy ? (
              <Spinner size="sm" />
            ) : (
              <span className="truncate text-sm" title={input}>
                {input}
              </span>
            )}
          </div>
          {preview && (
            <>
              {preview.warnings.length > 0 && (
                <details className="mb-2 text-sm">
                  <summary>{preview.warnings.length} preview warnings</summary>
                  {preview.warnings.map((w, i) => (
                    <p key={i}>{w}</p>
                  ))}
                </details>
              )}
              <div className="flex items-center gap-2 text-sm">
                <strong className="mr-auto">
                  {ids.size} of {folders.length} {folders.length === 1 ? "folder" : "folders"} ·{" "}
                  {total?.toLocaleString() ?? "Unknown"} {total === 1 ? "message" : "messages"}
                  {items > 0 && ` · ${items.toLocaleString()} ${items === 1 ? "other item" : "other items"}`}
                </strong>
                <Button size="sm" variant="ghost" onClick={() => setIds(new Set(folders.map((f) => f.id)))}>
                  Select all
                </Button>
                <Button size="sm" variant="ghost" onClick={() => setIds(new Set())}>
                  Clear
                </Button>
              </div>
              <p className="mb-1 text-xs text-muted-foreground">
                Each selection covers only what is in that folder itself. Parent folders are created as needed.
              </p>
              <div className="mt-1 min-h-28 max-h-52 overflow-auto rounded-lg border border-border">
                {!folders.length && <p className="p-4 text-sm">No folders were found in this PST.</p>}
                {folders.map((f) => (
                  <label
                    key={f.id}
                    className="flex cursor-pointer items-center gap-3 border-b border-border px-3 py-2 text-sm last:border-0 hover:bg-muted"
                  >
                    <input
                      type="checkbox"
                      checked={ids.has(f.id)}
                      onChange={() => {
                        const next = new Set(ids);
                        if (!next.delete(f.id)) next.add(f.id);
                        setIds(next);
                      }}
                    />
                    <span className="mr-auto break-all">{f.path.join(" / ")}</span>
                    <span className="tabular-nums">{contentText(f)}</span>
                  </label>
                ))}
              </div>
              <EmptyFoldersOption checked={empty} onChange={setEmpty} />
              <FollowUpOption checked={followUp} onChange={setFollowUp} />
              {folders.some((f) => (f.contacts ?? 0) > 0) && <ContactNotesOption checked={inNotes} onChange={setInNotes} />}
              <div className="flex items-center gap-3">
                <Button
                  variant="outline"
                  onClick={async () => {
                    try {
                      const path = await pickOutputFolder();
                      if (path) {
                        setParent(path);
                        setError("");
                      }
                    } catch (e) {
                      setError(String(e));
                    }
                  }}
                >
                  <FolderOpen />
                  Choose destination…
                </Button>
                <span className="min-w-0 truncate text-sm" title={output}>
                  {output || "A new subfolder will be created here."}
                </span>
                <Button
                  className="ml-auto"
                  disabled={!ids.size || !output || busy || (total === 0 && !items && !empty)}
                  onClick={start}
                >
                  Export <ArrowRight />
                </Button>
              </div>
            </>
          )}
        </>
      )}
      {run?.phase === "incomplete" && (
        <IncompleteView
          result={run}
          onAccepted={(folder, outputs) => setRun((r) => r && markAccepted(r, folder, outputs))}
          onTryAgain={() => {
            setRun(undefined);
            setError("");
          }}
          onConvertAnother={reset}
        />
      )}
      {run && run.phase !== "incomplete" && (
        <div className="mx-auto mt-8 w-full max-w-2xl space-y-4">
          <h1 className="text-xl font-semibold">
            {
              {
                running: "Exporting",
                done: doneHeading(run.outcome, "Export complete"),
                cancelled: "Export cancelled",
                error: "Export failed",
              }[run.phase]
            }
          </h1>
          {running && (
            <>
              <progress
                className="h-2 w-full accent-primary"
                aria-label="Export progress"
                max={total || 1}
                value={total ? Math.min(total, run.written + run.skipped) : undefined}
              />
              <p className="truncate text-sm">{run.folder || "Preparing folders…"}</p>
            </>
          )}
          <p className="text-sm">
            {run.written.toLocaleString()} {run.written === 1 ? "message" : "messages"} written
            {running && total != null && " of " + total.toLocaleString()} · {run.skipped} skipped ·{" "}
            {run.warnings} warnings
          </p>
          {itemsText(run).map((line) => <p key={line} className="text-sm">{line}</p>)}
          {originalsText(run) && <p className="text-sm">{originalsText(run)}</p>}
          {signatureText(run).map((line) => <p key={line} className="text-sm">{line}</p>)}
          {run.error && (
            <p role="alert" className="break-words text-destructive">
              {run.error}
            </p>
          )}
          {run.phase === "cancelled" && <p>No mailbox tree was published.</p>}
          <IssueList issues={run.issues} />
          <FolderList title="Files from this run were kept in:" folders={run.partials} />
          {run.preserved && <p className="break-all text-sm">Saved to {output}</p>}
          {run.preserved && <p className="text-sm">{IMPORT_HELP}</p>}
          {run.preserved && run.followUpTasks > 0 && (
            <p className="text-sm">{followUpHelp(run.followUpTasks)}</p>
          )}
          {run.report && (
            <p className="break-all text-sm text-muted-foreground">
              Report saved to {textReport(run.report)}. {REPORT_NOTE}
            </p>
          )}
          <Leftovers folders={run.leftovers} />
          {run.details.length > 0 && (
            <details className="text-sm" open={!running}>
              <summary>Recent warnings and skipped messages</summary>
              <ul>
                {run.details.map((d, i) => (
                  <li key={i} className="break-words">
                    {d}
                  </li>
                ))}
              </ul>
            </details>
          )}
          <div className="flex gap-2">
            {running ? (
              <Button
                variant="outline"
                disabled={busy || cancelling}
                onClick={async () => {
                  setCancelling(true);
                  try {
                    await cancelConvert();
                  } catch (e) {
                    setCancelling(false);
                    setError(String(e));
                  }
                }}
              >
                {cancelling ? "Cancelling…" : "Cancel export"}
              </Button>
            ) : (
              <>
                {run.preserved && (
                  <Button onClick={() => openFolder(output).catch((e) => setError(String(e)))}>
                    Show output
                  </Button>
                )}
                {run.report && (
                  <Button
                    variant="outline"
                    onClick={() =>
                      openFolder(textReport(run.report!)).catch((e) => setError(String(e)))
                    }
                  >
                    Show report
                  </Button>
                )}
                {!run.preserved && (
                  <Button
                    variant="outline"
                    onClick={() => {
                      setRun(undefined);
                      setError("");
                    }}
                  >
                    Back to folders
                  </Button>
                )}
                <Button variant="outline" onClick={reset}>
                  New conversion
                </Button>
              </>
            )}
          </div>
        </div>
      )}
      {error && (
        <p className="mt-3 break-words text-sm text-destructive" role="alert">
          {error}
        </p>
      )}
    </Shell>
  );
}
