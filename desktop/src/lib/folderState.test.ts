// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { describe, expect, it } from "vitest";
import { accountNoteText, folderStateText, isPlainlyEmpty, shownCount, onlineCalendars, warningsWithoutARow } from "./folderState";
import { effectiveRows, subfolderMessageCounts } from "./review";
import { mergeProfileSources } from "./profileConfig";
import type { DiscoveredSource, SourceRow } from "./types";

const row = (over: Partial<SourceRow>): SourceRow => ({
  id: "x", path: "C:\\p\\ImapMail\\imap.example.com\\INBOX", displayName: "x", messages: 0, bytes: 0, sourceBytes: 0,
  dateFrom: null, dateTo: null, warnings: 0, skipped: 0, ...over,
});

describe("a folder says why it shows no mail", () => {
  it("names the mail that Thunderbird lists, and never claims to know where it is", () => {
    expect(folderStateText(row({ state: "index-only", type: "mbox", listedMessages: 120 }))).toBe(
      "Thunderbird lists 120 messages here, but the file on this computer is empty. They may be on the mail server.");
    expect(folderStateText(row({ state: "index-only", type: "index", listedMessages: 1 }))).toBe(
      "Thunderbird lists 1 message here, but there is no mail file on this computer. It may be on the mail server.");
    expect(folderStateText(row({ state: "index-only", type: "index", listedMessages: 5, path: "C:\\p\\Mail\\Local Folders\\Old.msf" }))).toBe(
      "Thunderbird lists 5 messages here, but there is no mail file on this computer. They may be in another place.");
    expect(folderStateText(row({ state: "index-only", type: "index", listedMessages: null }))).toContain("cannot be read");
  });
  it("does not call a folder empty that Thunderbird never opened, or whose file is missing", () => {
    expect(folderStateText(row({ state: "not-read", type: "maildir" }))).toContain("will not be converted");
    const unseen = row({ state: "not-opened", type: "index", listedMessages: null });
    expect(folderStateText(unseen)).toBe("Thunderbird has never opened this folder. It may have mail on the mail server.");
    expect([shownCount(unseen), isPlainlyEmpty(unseen)]).toEqual(["–", false]);
    expect(folderStateText(row({ state: "index-only", type: "index", listedMessages: 0 }))).toBe("Thunderbird lists no messages here, but the mail file of this folder is missing.");
  });

  it("names the kinds that cannot be read", () => {
    expect(folderStateText(row({ state: "unsupported", type: "not-mbox" }))).toContain("does not look like mail");
    expect(folderStateText(row({ state: "unsupported", type: "search" }))).toContain("saved search");
    expect(folderStateText(row({ state: "unreadable", type: "unreadable" }))).toContain("could not be read");
  });
  it("says nothing about a folder that was read", () => {
    expect(folderStateText(row({ state: "ok", messages: 4 }))).toBeNull();
    expect(folderStateText(row({ state: "empty" }))).toBeNull();
    expect(folderStateText(row({}))).toBeNull();
  });
  it("shows a plain zero only for a file that was read and is empty", () => {
    expect(shownCount(row({ state: "empty" }))).toBe("0");
    expect(shownCount(row({}))).toBe("0"); // single files have no state
    expect(shownCount(row({ state: "ok", messages: 1234 }))).toBe((1234).toLocaleString());
    for (const state of ["index-only", "not-read", "unsupported", "unreadable"] as const) expect(shownCount(row({ state }))).toBe("–");
  });
});

it("keeps a folder with missing mail when empty folders are skipped, so that the report names it", () => {
  const rows = [row({ id: "a", state: "empty" }), row({ id: "b", state: "index-only", listedMessages: 9 }), row({ id: "c", state: "unsupported" })];
  expect(rows.map(isPlainlyEmpty)).toEqual([true, false, false]);
  expect(effectiveRows(rows, new Set(["a", "b", "c"]), true).map((r) => r.id)).toEqual(["b", "c"]);
});

it("counts the mail in subfolders when the names differ in upper and lower case", () => {
  const counts = subfolderMessageCounts([
    row({ id: "work", path: "C:\\p\\Work" }), row({ id: "plans", path: "C:\\p\\WORK.sbd\\Plans", messages: 5 }),
    row({ id: "old", path: "C:\\p\\Old.msf", type: "index" }), row({ id: "year", path: "C:\\p\\Old.sbd\\2025", messages: 2 }),
  ]);
  expect([counts.get("work"), counts.get("old")]).toEqual([5, 2]);
});

it("needs no scan of a folder without a mail file", () => {
  const found: DiscoveredSource = {
    path: "C:\\p\\Old.msf", type: "index", targetFolderPath: ["Old"], displayName: "Old", sourceBytes: 0, msfPath: null, accountId: null,
    state: "index-only", listedMessages: 40,
  };
  const [merged] = mergeProfileSources([found], { totals: { messages: 0, bytes: 0, sourceBytes: 0, sources: 0 }, sources: [], skipped: [], warnings: [] } as never);
  expect(merged).toMatchObject({ messages: 0, type: "index", state: "index-only", listedMessages: 40 });
});

it("says where the mail of an account is", () => {
  const note = { name: "alice@example.com", accountId: null, place: null };
  const moved = { ...note, state: "moved" as const, place: "D:\\Post" };
  expect(accountNoteText({ ...moved, result: "read" })).toBe("This is an old folder. Thunderbird now keeps the mail of alice@example.com in “D:\\Post”, which is in this list too.");
  expect(accountNoteText({ ...moved, result: "read" }, 312)).toContain("312 messages that Thunderbird no longer shows");
  expect(accountNoteText({ ...moved, result: "not-found" })).toContain("in “D:\\Post”, but no mail was found there");
  expect(accountNoteText({ ...moved, result: "unreadable" })).toContain("could not be read");
  expect(accountNoteText({ ...note, state: "delivers-elsewhere", place: "Local Folders" })).toBe(
    "Thunderbird puts new mail of alice@example.com in “Local Folders”. Look there for its messages.");
  expect(accountNoteText({ ...note, state: "no-folder" })).toBe("Thunderbird has the account alice@example.com, but no mail of it is on this computer.");
});

it("does not repeat a warning that a folder or a note already shows", () => {
  const warning = (code: string, path: string) => ({ code, path, targetFolderPath: null, segment: null, segmentIndex: null, relatedPaths: null, message: code });
  const kept = warningsWithoutARow([warning("not-mbox", "a"), warning("custom-mail-location", "root"), warning("symlink-skipped", "b")],
    [row({ path: "a", type: "not-mbox", state: "unsupported" })], [{ state: "moved", name: "x", accountId: null, place: null }]);
  expect(kept.map((w) => w.code)).toEqual(["symlink-skipped"]);
});

describe("calendars that are only online", () => {
  const w = (code: string, segment: string | null) => ({ code, path: "prefs.js", targetFolderPath: null, segment, segmentIndex: null, relatedPaths: null, message: "m" });
  it("names them once, on the page where calendars are chosen", () => {
    const all = [w("calendar-not-in-profile", "Holidays"), w("calendar-not-in-profile", null), w("invalid-folder-name", "x")];
    expect(onlineCalendars(all)).toEqual(["Holidays", "a calendar without a name"]);
    expect(warningsWithoutARow(all, [], []).map((x) => x.code)).toEqual(["invalid-folder-name"]);
  });
});
