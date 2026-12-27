// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { useState } from "react";
import { save } from "@tauri-apps/plugin-dialog";
import { FileText, FolderOpen } from "lucide-react";
import { FolderList } from "@/components/OutcomeNotes";
import { Shell } from "@/components/Shell";
import { Button } from "@/components/ui/button";
import { Spinner } from "@/components/ui/spinner";
import { copyLine, copyName, finishCopy, type Copy } from "@/lib/cleanCopy";
import { cancelConvert, openFolder, pickPst, runEngine } from "@/lib/engine";

/** Makes a copy of a PST that can be given to someone else. */
export function CleanCopyView({ back }: { back: () => void }) {
  const [copy, setCopy] = useState<Copy>();
  const [error, setError] = useState("");
  const [cancelling, setCancelling] = useState(false);
  const running = copy?.phase === "running";

  async function start() {
    setError("");
    setCancelling(false);
    let current: Copy = { phase: "running" };
    try {
      const input = await pickPst();
      if (!input) return;
      const output = await save({ defaultPath: copyName(input), filters: [{ name: "Outlook PST", extensions: ["pst"] }] });
      if (!output) return;
      setCopy(current);
      const code = await runEngine({ config: {}, outputDir: output, cleanCopyInput: input }, {
        line: (line) => { current = copyLine(current, line); },
        problem: setError,
      });
      setCopy(finishCopy(current, code));
    } catch (e) {
      setCopy({ phase: "error", error: String(e) });
    }
  }

  return (
    <Shell steps={["Source", "Copy", "Result"]} currentStep={copy ? (running ? 1 : 2) : 0}>
      <h1 className="text-xl font-semibold">Clean copy of a PST</h1>
      <p className="mt-1 text-sm text-muted-foreground">
        Use this before you give a PST to someone else. A PST from ContinuMail keeps the original form of each mail, and
        Outlook leaves deleted and edited text in the file. Neither is in the clean copy.
      </p>
      <ul className="my-4 list-disc space-y-1 pl-5 text-sm">
        <li>Everything that Outlook can show stays: also internet headers, Bcc and the Deleted Items folder. Delete what the other person must not see first.</li>
        <li>Mail from the clean copy can no longer be exported exactly as it was.</li>
        <li>Close Outlook first. Your PST is not changed.</li>
      </ul>
      {running && <p className="flex items-center gap-2 text-sm"><Spinner size="sm" /> Copying and comparing every item…</p>}
      {copy?.phase === "done" && <p className="break-all text-sm" role="status">The clean copy is ready: {copy.output}</p>}
      {copy?.phase === "cancelled" && <p className="text-sm" role="status">Cancelled. There is no copy.</p>}
      {copy?.phase === "error" && <p className="break-words text-sm text-destructive" role="alert">{copy.error}</p>}
      {!!copy?.leftovers?.length && (
        <FolderList title="An earlier copy was interrupted and left this file. It has everything that the PST has, so do not give it away:" folders={copy.leftovers} />
      )}
      {error && <p className="mt-2 break-words text-sm text-destructive" role="alert">{error}</p>}
      <div className="mt-4 flex gap-2">
        {running ? (
          <Button
            variant="outline"
            disabled={cancelling}
            onClick={() => {
              setCancelling(true);
              cancelConvert().catch((e) => { setCancelling(false); setError(String(e)); });
            }}
          >
            {cancelling ? "Cancelling…" : "Cancel"}
          </Button>
        ) : (
          <>
            {copy?.phase === "done" && copy.output && (
              <Button onClick={() => openFolder(copy.output!).catch((e) => setError(String(e)))}><FolderOpen /> Open folder</Button>
            )}
            <Button variant={copy?.phase === "done" ? "outline" : "default"} onClick={() => void start()}><FileText /> Choose PST…</Button>
            <Button variant="outline" onClick={back}>‹ Back</Button>
          </>
        )}
      </div>
    </Shell>
  );
}
