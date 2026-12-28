// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { Info, TriangleAlert } from "lucide-react";
import { accountNoteText, isMissing } from "@/lib/folderState";
import type { AccountNote, ProfileSourceRow } from "@/lib/types";

/** What the settings of Thunderbird say about accounts whose mail is not in the folders shown. Missing mail comes first. */
export function AccountNotes({ notes, rows }: { notes: AccountNote[]; rows?: ProfileSourceRow[] }) {
  // On the page with the folders, the note about an old folder belongs to its rows.
  const own = (n: AccountNote) => rows?.filter((r) => n.accountId !== null && r.accountId === n.accountId) ?? [];
  const missing = notes.filter(isMissing), others = notes.filter((n) => !isMissing(n) && (rows === undefined || n.result !== "read" || own(n).length > 0));
  return (
    <>
      {missing.length > 0 && (
        <div role="alert" className="mt-2 flex items-start gap-2 rounded-lg border border-primary bg-primary/10 px-3 py-2 text-sm text-foreground">
          <TriangleAlert className="mt-0.5 size-4 shrink-0 text-primary" />
          <ul className="max-h-28 min-w-0 flex-1 space-y-1 overflow-auto break-words">
            {missing.map((n, i) => <li key={i}>{accountNoteText(n)}</li>)}
          </ul>
        </div>
      )}
      {others.length > 0 && (
        <div role="note" className="mt-2 flex items-start gap-2 rounded-lg border border-border bg-card px-3 py-2 text-xs text-muted-foreground">
          <Info className="mt-0.5 size-4 shrink-0 text-primary" />
          <ul className="max-h-28 min-w-0 flex-1 space-y-1 overflow-auto break-words">
            {others.map((n, i) => <li key={i}>{accountNoteText(n, own(n).reduce((sum, r) => sum + r.messages, 0))}</li>)}
          </ul>
        </div>
      )}
    </>
  );
}

/** Accounts that show zero while nothing says why, and what to look at. */
export function EmptyAccounts({ names, root, noSettings }: { names: string[]; root?: string | null; noSettings?: boolean }) {
  if (names.length === 0) return null;
  const shown = names.slice(0, 3).join(", ") + (names.length > 3 ? ` and ${names.length - 3} more` : "");
  return (
    <div role="status" className="mt-2 flex items-start gap-2 rounded-lg border border-primary bg-primary/10 px-3 py-2 text-sm text-foreground">
      <TriangleAlert className="mt-0.5 size-4 shrink-0 text-primary" />
      <div className="min-w-0 flex-1 break-words">
        <p>No mail was found for {shown}. If Thunderbird shows mail there:</p>
        <ul className="mt-1 list-disc pl-4 text-xs text-muted-foreground">
          {root && <li>This may be an old profile. The folder that was read is “{root}”. In Thunderbird, Help › Troubleshooting Information shows the one in use. Go back to choose another.</li>}
          {noSettings
            ? <li>The settings file of this profile (prefs.js) is missing or damaged. It would say when the mail is in another place. In Thunderbird, open Account Settings and look at “Local Directory”, then go back and use Select folder tree to read that folder.</li>
            : <li>The settings of this profile name no other place for this mail, and the files here are empty.</li>}
        </ul>
      </div>
    </div>
  );
}
