// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { useState } from "react";
import { FolderOpen, TriangleAlert } from "lucide-react";
import { Button } from "@/components/ui/button";
import { FolderList, IssueList, Leftovers } from "@/components/OutcomeNotes";
import { acceptOutput, openFolder } from "@/lib/engine";
import { textReport, type OutcomeInfo } from "@/lib/outcome";

/** The result of a run that is not a complete conversion, in either direction. */
export function IncompleteView({
  result,
  published = [],
  onAccepted,
  onTryAgain,
  onConvertAnother,
}: {
  result: OutcomeInfo;
  /** Outputs of the same run that are complete. */
  published?: string[];
  onAccepted: (folder: string, outputs: string[]) => void;
  onTryAgain: () => void;
  onConvertAnother: () => void;
}) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const damaged = result.outcome === "source-damaged";
  const accepted = result.accepted.length > 0;
  const reveal = (path: string) => void openFolder(path).catch((e) => setError(String(e)));

  async function keep() {
    setBusy(true);
    setError("");
    try {
      for (const folder of result.partials) onAccepted(folder, await acceptOutput(folder));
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
            {damaged ? "Some items in the source could not be read" : "The conversion is not complete"}
          </h1>
          <p className="text-sm text-muted-foreground">
            {damaged
              ? "Everything readable was converted. Review what is missing before you use the result."
              : `Some information could not be converted correctly. ${result.partials.length > 0 ? "The result was kept in a separate folder. " : ""}Keep your original mailbox.`}
          </p>
        </div>
      </div>
      <IssueList issues={result.issues} />
      <FolderList title="The partial result was saved as:" folders={result.accepted} />
      <FolderList title="The result was kept in:" folders={result.partials} />
      <FolderList title="These outputs are complete:" folders={published} />
      <Leftovers folders={result.leftovers} />
      {error && <p role="alert" className="mt-3 break-words text-sm text-destructive">{error}</p>}
      <div className="mt-auto flex flex-wrap gap-3 pt-5">
        {result.canAccept && result.partials.length > 0 && (
          <Button disabled={busy} onClick={() => void keep()}>{busy ? "Saving…" : "Keep partial conversion"}</Button>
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
