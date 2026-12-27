// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import type { ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { expect, it } from "vitest";
import type { Account, AccountNote, ProfileSourceRow } from "@/lib/types";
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
  expect(page).not.toContain("All scanned mailbox files are empty");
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
  expect(page).toContain("All scanned mailbox files are empty");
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
  expect(page).not.toContain("No messages found in the scanned files");
});

it("says what leaving out empty folders does, also when folders have subfolders", () => {
  for (const rows of [[row("Drafts", "a")], [row("Inbox", "a", { targetFolderPath: ["a", "Inbox"] }), row("Inbox/Old", "a", { targetFolderPath: ["a", "Inbox", "Old"] })]])
    expect(review(rows)).toContain("Otherwise they are in the PST too, without content.");
});
