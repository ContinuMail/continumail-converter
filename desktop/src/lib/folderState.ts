// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import type { AccountNote, DiscoverWarning, SourceRow } from "./types";

// The store that is nearest to the folder, because a profile can lie anywhere.
const isServerFolder = (path: string) => ["imapmail", "news"].includes(/^.*[\\/](mail|imapmail|news(?=[\\/][^\\/]+[\\/][^\\/]+$))[\\/]/i.exec(path)?.[1].toLowerCase() ?? "");
const messages = (n: number) => `${n.toLocaleString()} message${n === 1 ? "" : "s"}`;

/** A folder whose file was read and has no mail, and for which Thunderbird lists none. Only then is "0" the whole truth. */
export const isPlainlyEmpty = (r: SourceRow): boolean => r.messages === 0 && (r.state ?? "empty") === "empty";

/** The count to show, or a dash when the folder may have mail that was not read. */
export const shownCount = (r: SourceRow): string =>
  r.messages === 0 && !isPlainlyEmpty(r) && r.state !== "ok" ? "–" : r.messages.toLocaleString();

/** Whether the program reads mail from it. A Maildir folder has a file for every mail. Other types are folders whose mail is missing. */
export const isReadable = (type: string): boolean => type === "mbox" || type === "maildir";

/** Why a folder shows no mail. Null when it was read. Nothing on this computer proves where missing mail is, so no text says that it is somewhere. */
export function folderStateText(r: SourceRow): string | null {
  const listed = r.listedMessages ?? null;
  switch (r.state) {
    case "index-only": {
      const file = r.type === "index" ? "there is no mail file on this computer" : "the file on this computer is empty";
      if (listed === null) return "Thunderbird has an index for this folder, but there is no mail file on this computer, and the index cannot be read.";
      if (listed === 0) return "Thunderbird lists no messages here, but the mail file of this folder is missing.";
      return `Thunderbird lists ${messages(listed)} here, but ${file}. ${listed === 1 ? "It" : "They"} may be ${isServerFolder(r.path) ? "on the mail server" : "in another place"}.`;
    }
    case "not-opened":
      return "Thunderbird has never opened this folder. It may have mail on the mail server.";
    case "not-read":
      return "This folder has files, but not where a mail program keeps its mail. They will not be converted.";
    case "unsupported":
      if (r.type === "search") return "This is a saved search. The mail that it shows is in other folders.";
      return "This file does not look like mail. It cannot be converted.";
    case "unreadable":
      return "This folder could not be read. Close Thunderbird and scan again.";
    default:
      return null;
  }
}

export function accountNoteText(note: AccountNote): string {
  switch (note.state) {
    case "moved":
      return `Thunderbird keeps the mail of ${note.name} in ${note.place ? `“${note.place}”` : "another place"}. That place was not read. Use Select folder tree to convert that folder.`;
    case "delivers-elsewhere":
      return `Thunderbird puts new mail of ${note.name} in “${note.place}”. Look there for its messages.`;
    default:
      return `Thunderbird has the account ${note.name}, but no mail of it is on this computer.`;
  }
}

/** The warnings that no folder or note on the page already explains. */
export function warningsWithoutARow(warnings: DiscoverWarning[], rows: SourceRow[], notes: AccountNote[]): DiscoverWarning[] {
  const explained = new Set(rows.filter((r) => r.state && r.state !== "ok" && r.state !== "empty").map((r) => r.path));
  const moved = notes.some((n) => n.state === "moved");
  return warnings.filter((w) => !explained.has(w.path) && !(moved && w.code === "custom-mail-location"));
}
