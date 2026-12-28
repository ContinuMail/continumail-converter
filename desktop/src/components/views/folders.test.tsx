// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import type { ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { expect, it } from "vitest";
import type { Account, AccountNote, DiscoverWarning, ProfileEntry, ProfileSourceRow } from "@/lib/types";
import { SelectView } from "./SelectView";
import { AccountsView } from "./AccountsView";
import { ReviewView } from "./ReviewView";

const none = () => {};
const text = (view: ReactNode) => renderToStaticMarkup(view).replace(/&#x27;/g, "'").replace(/<[^>]+>/g, "|");
const row = (id: string, accountId: string, over: Partial<ProfileSourceRow> = {}): ProfileSourceRow => ({
  id, path: id, displayName: id, messages: 0, bytes: 0, sourceBytes: 0, dateFrom: null, dateTo: null, warnings: 0, skipped: 0,
  targetFolderPath: [accountId, id], msfPath: null, accountId, type: "mbox", state: "empty", ...over,
});
const review = (sources: ProfileSourceRow[], notes: AccountNote[] = []) => text(
  <ReviewView sources={sources} checkedIds={new Set(sources.map((s) => s.id))} skipEmpty={false} sortBy="default" sortDir="asc" onSortChange={none}
    onToggle={none} onSkipEmptyChange={none} onContinue={none} onBack={none} pairedIds={new Set()} accountNotes={notes} />);
const account = (id: string): Account => ({ id, folderSegment: id, accountPath: id, store: "Mail", email: id, host: null, addressResolution: "identity" });
const accounts = (rows: ProfileSourceRow[], notes: AccountNote[]) => text(
  <AccountsView rows={rows} accounts={[account("a@example.com"), account("b@example.com")]} accountNotes={notes} selectedAccountKeys={new Set()} pstNames={{}}
    outputTarget={null} onOutputTargetChange={none} onToggleAccount={none} onSetPstName={none} onBack={none} onContinue={none} />);

it("shows a dash and a reason instead of zero for a folder whose mail is not here", () => {
  const page = review([row("Archive", "a", { type: "index", state: "index-only", listedMessages: 40 })]);
  expect(page).toContain("Thunderbird lists 40 messages here");
  expect(page).toContain("|–|");
  expect(page).not.toContain("|empty|");
  expect(page).not.toContain("No mail was found");
});

it("does not add that an address was not found when a note explains the account", () => {
  const unknown = { ...account("pop.example.com"), email: null, addressResolution: "not-found" as const };
  const view = (notes: AccountNote[]) => text(
    <AccountsView rows={[row("Inbox", "pop.example.com")]} accounts={[unknown]} accountNotes={notes} selectedAccountKeys={new Set()} pstNames={{}}
      outputTarget={null} onOutputTargetChange={none} onToggleAccount={none} onSetPstName={none} onBack={none} onContinue={none} />);
  expect(view([])).toContain("address not found");
  expect(view([{ state: "moved", name: "a@example.com", accountId: "pop.example.com", place: "D:\\Post" }])).not.toContain("address not found");
});

it("still shows a plain zero for a folder that is empty", () => {
  const page = review([row("Drafts", "a")]);
  expect(page).toContain("|empty|");
  expect(page).toContain("|0|");
  expect(page).toContain("No mail was found for a. If Thunderbird shows mail there");
});

it("says at the account where its mail is, and shows an account that has no folder", () => {
  const page = accounts([row("Inbox", "a@example.com"), row("Sent", "b@example.com", { state: "index-only", type: "index", listedMessages: 1200 })], [
    { state: "delivers-elsewhere", name: "a@example.com", accountId: "a@example.com", place: "Local Folders" },
    { state: "no-folder", name: "c@example.com", accountId: null, place: null },
  ]);
  expect(page).toContain("puts new mail of a@example.com in “Local Folders”");
  expect(page).toContain("Thunderbird has the account c@example.com");
  expect(page).toContain("The mail of 1 folder cannot be converted");
  expect(page).toContain((1200).toLocaleString());
  expect(page).not.toContain("No mail was found");
});

it("says what leaving out empty folders does, also when folders have subfolders", () => {
  for (const rows of [[row("Drafts", "a")], [row("Inbox", "a", { targetFolderPath: ["a", "Inbox"] }), row("Inbox/Old", "a", { targetFolderPath: ["a", "Inbox", "Old"] })]])
    expect(review(rows)).toContain("Otherwise they are in the PST too, without content.");
});

// Issue 121: "they are all 0 messages except for a couple". One folder with mail must not hide the reason for the others.
it("gives a reason for every account that shows zero, also when others have mail", () => {
  const rows = [row("Inbox", "a@example.com"), row("Sent", "b@example.com", { messages: 5, state: "ok" })];
  const view = (warnings: DiscoverWarning[]) => text(
    <AccountsView rows={rows} accounts={[account("a@example.com"), account("b@example.com")]} profileRoot={"C:\\Old"} warnings={warnings} selectedAccountKeys={new Set()} pstNames={{}}
      outputTarget={null} onOutputTargetChange={none} onToggleAccount={none} onSetPstName={none} onBack={none} onContinue={none} />);
  expect(view([])).toContain("No mail was found for a@example.com. If Thunderbird");
  expect(view([])).toContain("This may be an old profile. The folder that was read is “C:\\Old”");
  expect(view([{ code: "settings-missing", path: "", targetFolderPath: null, segment: null, segmentIndex: null, relatedPaths: null, message: "" }])).toContain("prefs.js");
  expect(review(rows)).toContain("No mail was found for a@example.com");
});

it("does not worry anybody about local folders that were never used", () => {
  const local = { ...account("Local Folders"), addressResolution: "local-folders" as const };
  const view = (name: string) => text(
    <AccountsView rows={[row(name, "Local Folders")]} accounts={[local]} selectedAccountKeys={new Set()} pstNames={{}}
      outputTarget={null} onOutputTargetChange={none} onToggleAccount={none} onSetPstName={none} onBack={none} onContinue={none} />);
  expect(view("Trash")).not.toContain("No mail was found");
  expect(view("My work")).toContain("No mail was found for Local Folders");
});

it("shows where moved mail was read from, and says loudly when its place is not there", () => {
  const place = "D:\\Post\\a", moved: Account = { ...account("a@example.com"), id: place, accountPath: place };
  const page = renderToStaticMarkup(
    <AccountsView rows={[row("Inbox", place, { messages: 5, state: "ok" }), row("Old", "b@example.com")]} accounts={[moved, account("b@example.com")]} profileRoot={"C:\\P"}
      accountNotes={[{ state: "moved", name: "a@example.com", accountId: "b@example.com", place, result: "read" }, { state: "moved", name: "c@example.com", accountId: null, place: "E:\\Post", result: "not-found" }]}
      selectedAccountKeys={new Set()} pstNames={{}} outputTarget={null} onOutputTargetChange={none} onToggleAccount={none} onSetPstName={none} onBack={none} onContinue={none} />);
  expect(page).toContain("Read from “D:\\Post\\a”");
  expect(page).toContain("This is an old folder");
  expect(page.slice(page.indexOf('role="alert"'))).toContain("in “E:\\Post”, but no mail was found there");
  expect(page).not.toContain("No mail was found for");
});

it("offers the profiles of a chosen folder with their size and last use", () => {
  const profile = (path: string, more: Partial<ProfileEntry>): ProfileEntry => ({ name: path, path, isDefault: false, accounts: [path + "@example.com"], convertible: true, ...more });
  const page = text(
    <SelectView files={[]} outputTarget={null} inputMode="profile" profileRoot={null} folderTreeDiscovery={null} folderTreeDiscovering={false}
      sourceError="There are several profiles in this folder. Choose one of them."
      foundProfiles={[profile("old", { mailBytes: 0 }), profile("new", { mailBytes: 5_000_000, lastUsed: Date.UTC(2026, 11, 28, 12) })]}
      onFilesChange={none} onOutputTargetChange={none} onInputModeChange={none} onProfileRootChange={none} onFolderTreeRootChange={none} onAutomaticProfileRootChange={none} onContinue={none} />);
  expect(page).toContain("Choose one of them");
  expect(page.indexOf("old@example.com")).toBeLessThan(page.indexOf("No mail in this folder"));
  expect(page).toMatch(/new@example\.com.*of mail · last used .*2026/);
});

it("says on the page with the folders why an old folder is not selected, and nothing when it was left out", () => {
  const note: AccountNote = { state: "moved", name: "a@example.com", accountId: "old", place: "D:\\Post", result: "read" };
  expect(review([row("Inbox", "old", { messages: 312, state: "ok" })], [note])).toContain("312 messages that Thunderbird no longer shows");
  expect(review([row("Inbox", "D:\\Post", { messages: 5, state: "ok" })], [note])).not.toContain("old folder");
});
