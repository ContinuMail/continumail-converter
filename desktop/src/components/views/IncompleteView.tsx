// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { useState } from "react";
import { FolderOpen, TriangleAlert } from "lucide-react";
import { Button } from "@/components/ui/button";
import { DownloadHelp, LostMailQuestion, ResultCounts } from "@/components/MissingMail";
import { FolderList, IssueList, Leftovers } from "@/components/OutcomeNotes";
import { acceptOutput, openFolder } from "@/lib/engine";
import { canDownload, isMailMissing, keepable, notesLeftOut, REPORT_NOTE, textReport, type OutcomeInfo } from "@/lib/outcome";

/** The result of a run that is not a complete conversion, in either direction. */
export function IncompleteView({
  result,
  converted,
  published = [],
  onAccepted,
  onTryAgain,
  onConvertAnother,
}: {
  result: OutcomeInfo;
  converted?: number;
  /** Outputs of the same run that are complete. */
  published?: string[];
  onAccepted: (folder: string, outputs: string[]) => void;
  onTryAgain: () => void;
  onConvertAnother: () => void;
}) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [details, setDetails] = useState(false);
  const [left, setLeft] = useState(false);
  const damaged = result.outcome === "source-damaged";
  const accepted = result.accepted.length > 0;
  const canKeep = keepable(result);
  const held = result.partials.filter((p) => !canKeep.includes(p));
  const missing = isMailMissing(result);
  const notes = notesLeftOut(result);
  // Only mail that is not on this computer, or notes of Outlook, are missing in an output, so the user can keep it.
  const partly = !damaged && (missing || notes > 0) && (accepted || canKeep.length > 0);
  const lost = result.unavailable?.lostLocally ?? 0;
  const asks = lost > 0 && canKeep.length > 0 && !left;
  const reveal = (path: string) => void openFolder(path).catch((e) => setError(String(e)));

  async function keep() {
    setBusy(true);
    setError("");
    try {
      for (const folder of canKeep) onAccepted(folder, await acceptOutput(folder));
    } catch (e) {
      setError(String(e));
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="flex flex-1 flex-col">
      <div className="flex items-center gap-3.5">
        <div className="flex size-11 shrink-0 items-center justify-center rounded-full bg-destructive">
          <TriangleAlert className="size-6 text-white" />
        </div>
        <div>
          {accepted && <p className="text-xs font-semibold uppercase text-muted-foreground">Partial conversion</p>}
          <h1 className="text-xl font-semibold text-foreground">
            {damaged ? "Some items in the source could not be read" : partly ? "Conversion partially completed" : "The conversion is not complete"}
          </h1>
          <p className="text-sm text-muted-foreground">
            {damaged
              ? "Everything readable was converted. Review what is missing before you use the result."
              : partly
              ? "The result is not a complete copy. Keep your original mailbox."
              : `Some information could not be converted correctly. ${result.partials.length > 0 ? "The result was kept in a separate folder. " : ""}Keep your original mailbox.`}
          </p>
        </div>
      </div>
      {missing && <ResultCounts result={result} converted={converted} />}
      {partly && notes > 0 && (
        <p className="mt-4 text-sm text-foreground">
          {notes === 1 ? "One note or journal entry was" : `${notes.toLocaleString()} notes or journal entries were`} left out, because Thunderbird has no place for them. Keep your PST to read them in Outlook.
        </p>
      )}
      {canDownload(result) && <DownloadHelp />}
      {asks && <LostMailQuestion count={lost} busy={busy} onLeave={() => setLeft(true)} onContinue={() => void keep()} />}
      {left && canKeep.length > 0 && <p role="status" className="mt-4 text-sm text-foreground">The result stays withheld. You can still keep it below.</p>}
      <div hidden={partly && missing && !details}>
        <IssueList issues={result.issues} />
        {result.report && <p className="mt-3 text-sm text-muted-foreground">{REPORT_NOTE}</p>}
      </div>
      <FolderList title="The partial result was saved as:" folders={result.accepted} />
      {partly ? (
        <>
          <FolderList title="The partial result is in:" folders={canKeep} />
          <FolderList title="These results cannot be kept. The details say why:" folders={held} />
        </>
      ) : <FolderList title="The result was kept in:" folders={result.partials} />}
      <FolderList title="These outputs are complete:" folders={published} />
      <Leftovers folders={result.leftovers} />
      {canKeep.length > 0 && (
        <p className="mt-4 text-sm text-muted-foreground">Keeping it saves the result with “(partial)” in its name. It still counts as not complete.</p>
      )}
      {error && <p role="alert" className="mt-3 break-words text-sm text-destructive">{error}</p>}
      <div className="mt-auto flex flex-wrap gap-3 pt-5">
        {partly && missing && <Button variant="outline" aria-expanded={details} onClick={() => setDetails(!details)}>{details ? "Hide details" : "View details"}</Button>}
        {canKeep.length > 0 && !asks && (
          <Button variant={left ? "outline" : "default"} disabled={busy} onClick={() => void keep()}>{busy ? "Saving…" : "Keep partial conversion"}</Button>
        )}
        {result.report && <Button variant="outline" onClick={() => reveal(textReport(result.report!))}>Show report</Button>}
        {(accepted || result.partials.length > 0) && (
          <Button variant="outline" onClick={() => reveal(result.accepted[0] ?? result.partials[0])}><FolderOpen /> Open folder</Button>
        )}
        <Button variant="outline" disabled={busy} onClick={onTryAgain}>Try again</Button>
        <Button variant="outline" disabled={busy} onClick={onConvertAnother}>Convert another</Button>
      </div>
    </div>
  );
}
