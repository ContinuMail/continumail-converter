// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { Info } from "lucide-react";
import { accountNoteText } from "@/lib/folderState";
import type { AccountNote } from "@/lib/types";

/** What the settings of Thunderbird say about accounts whose mail is not in the folders shown. */
export function AccountNotes({ notes }: { notes: AccountNote[] }) {
  if (notes.length === 0) return null;
  return (
    <div role="note" className="mt-2 flex items-start gap-2 rounded-lg border border-border bg-card px-3 py-2 text-xs text-muted-foreground">
      <Info className="mt-0.5 size-4 shrink-0 text-primary" />
      <ul className="max-h-28 min-w-0 flex-1 space-y-1 overflow-auto break-words">
        {notes.map((n, i) => <li key={i}>{accountNoteText(n)}</li>)}
      </ul>
    </div>
  );
}
