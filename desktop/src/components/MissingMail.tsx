// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { Button } from "@/components/ui/button";
import type { OutcomeInfo } from "@/lib/outcome";

/** What was converted, what is not on this computer, and what went wrong. Unknown content gets no number of mails. */
export function ResultCounts({ result, converted }: { result: OutcomeInfo; converted?: number }) {
  const { unavailable, conversionErrors } = result;
  const rows: [number, string, string][] = [];
  if (converted !== undefined) rows.push([converted, "message converted", "messages converted"]);
  if (unavailable) {
    const { messages, foldersUnknown: folders, accountsUnknown: accounts } = unavailable;
    if (messages > 0) rows.push([messages, "message unavailable locally", "messages unavailable locally"]);
    if (unavailable.lostLocally) rows.push([unavailable.lostLocally, "message missing from local folders", "messages missing from local folders"]);
    if (folders > 0) rows.push([folders, "folder of a mail server with an unknown amount of mail", "folders of a mail server with an unknown amount of mail"]);
    if (accounts > 0) rows.push([accounts, "account without mail on this computer. How much mail it has is unknown", "accounts without mail on this computer. How much mail they have is unknown"]);
  }
  if (conversionErrors !== null) rows.push([conversionErrors, "conversion error", "conversion errors"]);
  return (
    <dl className="mt-4 text-sm text-foreground">
      {rows.map(([count, one, many]) => (
        <div key={many} className="flex gap-3 py-0.5">
          <dt className="w-20 shrink-0 text-right font-semibold tabular-nums">{count.toLocaleString()}</dt>
          <dd>{count === 1 ? one : many}</dd>
        </div>
      ))}
    </dl>
  );
}

/** Nothing can bring this mail back but a backup, so the user must say that the result may go without it. */
export function LostMailQuestion({ count, busy, onLeave, onContinue }: { count: number; busy: boolean; onLeave: () => void; onContinue: () => void }) {
  const one = count === 1;
  return (
    <section aria-labelledby="lost-mail" className="mt-4 rounded-md border border-destructive p-3 text-sm">
      <h2 id="lost-mail" className="font-semibold text-foreground">
        {count.toLocaleString()} {one ? "message is" : "messages are"} missing from your local folders
      </h2>
      <p className="mt-1 text-muted-foreground">
        Thunderbird lists {one ? "it" : "them"}, but the mail file does not have {one ? "it" : "them"}. The file may have been cut off or replaced.
        This mail cannot be downloaded again. If you have a backup, put the folder back and convert again.
      </p>
      <p className="mt-2 text-foreground">Do you want to keep the result without {one ? "it" : "them"}?</p>
      <div className="mt-3 flex flex-wrap gap-3">
        <Button disabled={busy} onClick={onLeave}>Leave it withheld</Button>
        <Button variant="outline" disabled={busy} onClick={onContinue}>{busy ? "Saving…" : `Continue without ${one ? "it" : "them"}`}</Button>
      </div>
    </section>
  );
}

export function DownloadHelp() {
  return (
    <div className="mt-4 text-sm text-muted-foreground">
      <p className="text-foreground">Some messages have not been downloaded by Thunderbird, or are no longer on this computer.</p>
      <p>To convert them too:</p>
      <ol className="list-decimal pl-5">
        <li>In Thunderbird, open Account Settings &gt; Synchronization &amp; Storage. Keep the messages of the account on this computer, of any age and size.</li>
        <li>Open the folders that are missing, and choose File &gt; Offline &gt; Download/Sync Now.</li>
        <li>Wait until it is finished, close Thunderbird, and convert again.</li>
      </ol>
    </div>
  );
}
