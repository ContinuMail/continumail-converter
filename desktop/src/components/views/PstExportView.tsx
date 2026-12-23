// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { useMemo, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";
import { open } from "@tauri-apps/plugin-dialog";
import { FileText, FolderOpen, ArrowRight } from "lucide-react";
import { Shell } from "@/components/Shell";
import { Button } from "@/components/ui/button";
import { Spinner } from "@/components/ui/spinner";
import { FolderList, IssueList, Leftovers } from "@/components/OutcomeNotes";
import { IncompleteView } from "@/components/views/IncompleteView";
import { doneHeading, markAccepted, textReport } from "@/lib/outcome";
import { pickOutputFolder, openFolder, cancelConvert } from "@/lib/engine";
import {
  exportLine,
  finishExport,
  initialRun,
  exportPath,
  readPreview,
  selectedTotal,
  type Preview,
  type Run,
} from "@/lib/pstExport";

export function Direction({
  reverse,
  change,
  disabled,
}: {
  reverse: boolean;
  change: () => void;
  disabled?: boolean;
}) {
  return (
    <div
      role="group"
      aria-label="Conversion direction"
      className="mb-5 flex self-start rounded-lg border border-border bg-muted p-1"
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
  );
}

export function PstExportView({ back }: { back: () => void }) {
  const [input, setInput] = useState("");
  const [preview, setPreview] = useState<Preview>();
  const [ids, setIds] = useState(new Set<number>());
  const [parent, setParent] = useState("");
  const [empty, setEmpty] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [run, setRun] = useState<Run>();
  const [cancelling, setCancelling] = useState(false);
  const output = exportPath(parent, input);
  const folders = preview?.folders ?? [];
  const total = useMemo(() => selectedTotal(folders, ids), [folders, ids]);
  const running = run?.phase === "running";

  async function choose() {
    setError("");
    setBusy(true);
    try {
      const path = await open({ multiple: false, filters: [{ name: "Outlook PST", extensions: ["pst"] }] });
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
    const cleanup: UnlistenFn[] = [];
    try {
      cleanup.push(
        await listen("convert://kill-failed", () =>
          setError("Unable to stop the engine. Wait for it to exit before opening the output."),
        ),
      );
      cleanup.push(
        await listen("convert://close-blocked", () =>
          setError("Wait for the export to finish or use Cancel before closing ContinuMail."),
        ),
      );
      cleanup.push(
        await listen<string>("convert://line", (event) => {
          current = exportLine(current, event.payload);
          if (current.phase === "running") setRun(current);
        }),
      );
      let finish!: (code: number | null) => void;
      const exited = new Promise<number | null>((resolve) => {
        finish = resolve;
      });
      cleanup.push(await listen<number | null>("convert://exit", (event) => finish(event.payload)));
      setRun(initialRun);
      await invoke("start_convert", {
        config: { stamp: preview.stamp, ids: [...ids] },
        outputDir: output,
        exportInput: input,
        includeEmpty: empty,
      });
      setBusy(false);
      const code = await exited;
      // Allow a queued terminal event on the separate line channel to finish.
      if (current.phase === "running") await new Promise((resolve) => setTimeout(resolve, 50));
      setError("");
      setRun(finishExport(current, code, output));
    } catch (e) {
      setRun({ ...current, phase: "error", error: String(e) });
    } finally {
      cleanup.forEach((stop) => stop());
      setBusy(false);
    }
  }

  const reset = () => {
    setRun(undefined);
    setInput("");
    setPreview(undefined);
    setParent("");
    setEmpty(false);
    setError("");
  };

  return (
    <Shell
      steps={["Source", "Folders", "Export", "Result"]}
      currentStep={run ? (running ? 2 : 3) : preview ? 1 : 0}
    >
      {!run && (
        <>
          <Direction reverse disabled={busy} change={back} />
          <h1 className="text-xl font-semibold">Export Outlook mail to mbox</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            Close Outlook and choose a copy of a Unicode PST. Only mail folders are exported.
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
                </strong>
                <Button size="sm" variant="ghost" onClick={() => setIds(new Set(folders.map((f) => f.id)))}>
                  Select all
                </Button>
                <Button size="sm" variant="ghost" onClick={() => setIds(new Set())}>
                  Clear
                </Button>
              </div>
              <p className="mb-1 text-xs text-muted-foreground">
                Each selection covers only that folder’s own messages. Parent folders are created as needed.
              </p>
              <div className="mt-1 min-h-28 max-h-52 overflow-auto rounded-lg border border-border">
                {!folders.length && <p className="p-4 text-sm">No mail folders were found in this PST.</p>}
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
                    <span className="tabular-nums">{f.count?.toLocaleString() ?? "Unknown"}</span>
                  </label>
                ))}
              </div>
              <label className="my-3 flex items-center gap-2 text-sm">
                <input type="checkbox" checked={empty} onChange={(e) => setEmpty(e.target.checked)} />
                Include empty folders
              </label>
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
                  disabled={!ids.size || !output || busy || (total === 0 && !empty)}
                  onClick={start}
                >
                  Export mail <ArrowRight />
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
                running: "Exporting mail",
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
          {run.error && (
            <p role="alert" className="break-words text-destructive">
              {run.error}
            </p>
          )}
          {run.phase === "cancelled" && <p>No mailbox tree was published.</p>}
          <IssueList issues={run.issues} />
          <FolderList title="Files from this run were kept in:" folders={run.partials} />
          {run.preserved && <p className="break-all text-sm">Mail saved to {output}</p>}
          {run.report && (
            <p className="break-all text-sm text-muted-foreground">
              Report saved to {textReport(run.report)}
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
