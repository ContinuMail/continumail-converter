// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { accountKeyForRow } from "./accounts";
import { formatBytes } from "./format";
import type { Account, AccountNote, DiscoverWarning, ProfileSourceRow, SourceRow } from "./types";

// The store that is nearest to the folder, because a profile can lie anywhere.
const isServerFolder = (path: string) => ["imapmail", "news"].includes(/^.*[\\/](mail|imapmail|news(?=[\\/][^\\/]+[\\/][^\\/]+$))[\\/]/i.exec(path)?.[1].toLowerCase() ?? "");
const messages = (n: number) => `${n.toLocaleString()} message${n === 1 ? "" : "s"}`;

/** A folder whose file was read and has no mail, and for which Thunderbird lists none. Only then is "0" the whole truth. */
export const isPlainlyEmpty = (r: SourceRow): boolean => r.messages === 0 && (r.state ?? "empty") === "empty";

/** What the scan itself tells about a file. One that could not be read, or has data without mail, must not pass for an empty one. */
export const withScanState = <R extends SourceRow>(r: R): R =>
  r.failed ? { ...r, state: "unreadable" as const } : r.messages === 0 && r.sourceBytes > 0 ? { ...r, state: "no-mail" as const } : r;

/** What the run compares the source with. */
export const scannedOf = (r: SourceRow) =>
  r.modified !== undefined && !r.failed ? { scanned: { bytes: r.sourceBytes, modified: r.modified, messages: r.messages, deleted: r.deleted } } : {};

/** The count to show, or a dash when the folder may have mail that was not read. */
export const shownCount = (r: SourceRow): string =>
  r.messages === 0 && !isPlainlyEmpty(r) && r.state !== "ok" ? "–" : r.messages.toLocaleString();

/** Whether the program reads mail from it. A Maildir folder has a file for every mail. Other types are folders whose mail is missing. */
export const isReadable = (type: string): boolean => type === "mbox" || type === "maildir";

/** Why a folder shows no mail. Null when it was read. Nothing on this computer proves where missing mail is, so no text says that it is somewhere. */
export function folderStateText(r: SourceRow): string | null {
  const listed = r.listedMessages ?? null;
  if (r.removedAccount)
    return `This is an old folder of an account that was removed from Thunderbird. ${listed ? `It lists ${messages(listed)}, but none of its` : "No"} mail is on this computer.`;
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
    case "moved":
      return `This folder is a link${r.place ? ` to “${r.place}”` : ""}, but that place cannot be opened. If it is on a drive or network that is not connected, connect it and scan again.`;
    case "no-mail":
      return `This file has ${formatBytes(r.sourceBytes)} of data, but no mail was found in it. The report will name it.`;
    case "unreadable":
      return "This folder could not be read. Close Thunderbird and scan again.";
    default:
      return null;
  }
}

/** @param messages In the old folder of an account whose mail was read in another place. */
export function accountNoteText(note: AccountNote, messages = 0): string {
  switch (note.state) {
    case "moved":
      if (note.result === "read" && messages > 0)
        return `This is an old folder with ${messages.toLocaleString()} message${messages === 1 ? "" : "s"} that Thunderbird no longer shows. It now keeps the mail of ${note.name} in “${note.place}”, which is in this list too. Its own messages are converted only when it is selected.`;
      if (note.result === "read") return `This is an old folder. Thunderbird now keeps the mail of ${note.name} in “${note.place}”, which is in this list too.`;
      if (note.result === "not-found" && note.place)
        return `Thunderbird keeps the mail of ${note.name} in “${note.place}”, but no mail was found there. If it is on a drive or network that is not connected, connect it and scan again.`;
      return `Thunderbird keeps the mail of ${note.name} in ${note.place ? `“${note.place}”` : "another place"}, but that place could not be read. Close Thunderbird and scan again.`;
    case "delivers-elsewhere":
      return `Thunderbird puts new mail of ${note.name} in “${note.place}”. Look there for its messages.`;
    default:
      return `Thunderbird has the account ${note.name}, but no mail of it is on this computer.`;
  }
}

/** Whether mail of the account is missing here, so that the note must not be overlooked. */
export const isMissing = (note: AccountNote): boolean => note.result !== "read" && note.state !== "delivers-elsewhere";

/** The old folders of accounts whose mail was read in another place that is in the list too. Thunderbird does not show them, and they often hold copies of the same mail. */
export function oldFolders(rows: ProfileSourceRow[], notes: AccountNote[]): Set<string> {
  const plain = (path: string) => path.replace(/\//g, "\\").replace(/\\+$/, "").toLowerCase();
  // An empty place cannot stand for the mail that is still in the old folder.
  const read = new Set(rows.filter((r) => r.messages > 0).map((r) => plain(accountKeyForRow(r))));
  return new Set(notes.filter((n) => n.result === "read" && n.accountId && n.place && plain(n.place) !== plain(n.accountId) && read.has(plain(n.place))).map((n) => n.accountId!));
}

// Thunderbird makes Local Folders with these in every profile, and many people never use them.
const isUnused = (rows: ProfileSourceRow[]) => rows.every((r) => ["trash", "unsent messages", "outbox"].includes(r.targetFolderPath[r.targetFolderPath.length - 1].toLowerCase()));

/** The accounts that show zero while nothing says why. */
export function unexplainedAccounts(rows: ProfileSourceRow[], accounts: Account[], notes: AccountNote[]): string[] {
  const byKey = new Map<string, ProfileSourceRow[]>();
  for (const r of rows) byKey.set(accountKeyForRow(r), [...(byKey.get(accountKeyForRow(r)) ?? []), r]);
  const accountOf = (key: string) => accounts.find((a) => a.id === key);
  return [...byKey]
    .filter(([key, own]) => own.every(isPlainlyEmpty) && !notes.some((n) => n.accountId === key) && !(accountOf(key)?.addressResolution === "local-folders" && isUnused(own)))
    .map(([key, own]) => accountOf(key)?.email ?? accountOf(key)?.folderSegment ?? own[0].targetFolderPath[0] ?? key);
}

/** Each text once, with the files or folders it is about. A settings file or database says nothing to the user. */
export function warningsByText(warnings: DiscoverWarning[], root?: string): { message: string; places: string[] }[] {
  const texts = new Map<string, string[]>();
  for (const w of warnings) {
    const places = texts.get(w.message) ?? [];
    if (w.path && w.path !== root && !/\.(js|sqlite)$/i.test(w.path) && !w.message.includes(w.path) && !places.includes(w.path)) places.push(w.path);
    texts.set(w.message, places);
  }
  return [...texts].map(([message, places]) => ({ message, places }));
}

/** The calendars that Thunderbird shows and that are not on this computer. The options page names them, where calendars are chosen. */
export const onlineCalendars = (warnings: DiscoverWarning[]): string[] =>
  warnings.filter((w) => w.code === "calendar-not-in-profile").map((w) => w.segment || "a calendar without a name");

/** The warnings that no folder or note on the page already explains. */
export function warningsWithoutARow(warnings: DiscoverWarning[], rows: SourceRow[], notes: AccountNote[]): DiscoverWarning[] {
  const explained = new Set(rows.filter((r) => r.state && r.state !== "ok" && r.state !== "empty").map((r) => r.path));
  const moved = notes.some((n) => n.state === "moved");
  return warnings.filter((w) => !explained.has(w.path) && !(moved && w.code === "custom-mail-location") && w.code !== "settings-missing" && w.code !== "calendar-not-in-profile");
}
