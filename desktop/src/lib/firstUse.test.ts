// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
import { describe, it, expect } from "vitest";
import { ofSelectedAccounts } from "./alsoConvert";
import { folderStateText, isPlainlyEmpty, scannedOf, warningsByText, withScanState } from "./folderState";
import { buildConfigFromOptions, defaultOptions } from "./options";
import { mergeProfileSources } from "./profileConfig";
import type { Account, DiscoveredSource, SourceRow } from "./types";

const row = (id: string, more: Partial<SourceRow> = {}): SourceRow => ({
  id, path: `C:/${id}.mbox`, displayName: id, messages: 1, bytes: 9, sourceBytes: 9, dateFrom: null, dateTo: null, warnings: 0, skipped: 0,
  modified: "2026-12-28T06:00:00.1234567Z", ...more,
});

describe("chosen files", () => {
  const rows = [
    row("mail"), row("locked", { messages: 0, failed: true }), row("text", { messages: 0 }), row("empty", { messages: 0, sourceBytes: 0 }),
  ].map(withScanState);

  it("only a file without data passes for an empty one", () => {
    expect(rows.filter(isPlainlyEmpty).map((r) => r.id)).toEqual(["empty"]);
    expect(rows.map(folderStateText).map((t) => t !== null)).toEqual([false, true, true, false]);
  });

  it("skipping empty folders keeps the others, so that the report names them", () => {
    const { config } = buildConfigFromOptions(rows, new Set(rows.map((r) => r.id)), true, defaultOptions(), "C:/out/A.pst");
    expect(config.outputs[0].sources.map((s) => s.path)).toEqual(["C:/mail.mbox", "C:/locked.mbox", "C:/text.mbox"]);
  });

  it("the run gets what the scan saw", () => {
    const { config } = buildConfigFromOptions([rows[0]], new Set(["mail"]), false, defaultOptions(), "C:/out/A.pst");
    expect(config.outputs[0].sources[0].scanned).toEqual({ bytes: 9, modified: "2026-12-28T06:00:00.1234567Z", messages: 1 });
    expect(scannedOf(rows[1])).toEqual({});
    // Without a time the number of messages can still show a loss.
    expect(scannedOf(row("x", { modified: null, deleted: 1 }))).toEqual({ scanned: { bytes: 9, modified: null, messages: 1, deleted: 1 } });
  });
});

it("a profile keeps the time of the scan too", () => {
  const found = { path: "C:/mail.mbox", type: "mbox", targetFolderPath: ["a", "Inbox"], sourceBytes: 9, msfPath: null, accountId: "a", state: "ok" } as unknown as DiscoveredSource;
  const merged = mergeProfileSources([found], { kind: "scan", totals: { messages: 1, bytes: 9, sourceBytes: 9, sources: 1 }, sources: [row("mail")] });
  expect(scannedOf(merged[0])).toHaveProperty("scanned.modified", "2026-12-28T06:00:00.1234567Z");
});

it("an account that is not selected keeps its calendars and address books", () => {
  const accounts = [{ id: "A" }, { id: "B" }] as unknown as Account[];
  const items = [{ accountId: "A", displayName: "a" }, { accountId: "B", displayName: "b" }, { accountId: null, displayName: "local" }, { accountId: "gone", displayName: "unknown" }];
  expect(ofSelectedAccounts(items, accounts, new Set(["A"]))).toEqual({ kept: [items[0], items[2], items[3]], leftOut: ["b"] });
});

describe("notes about old folders", () => {
  it("says each text once and names every folder", () => {
    const w = (path: string, message: string) => ({ code: "x", path, message, targetFolderPath: null, segment: null, segmentIndex: null, relatedPaths: null });
    expect(warningsByText([w("D:/a", "old"), w("D:/b", "old"), w("D:/a", "old"), w("C:/p", "about all"), w("C:/p/prefs.js", "a list")], "C:/p")).toEqual([
      { message: "old", places: ["D:/a", "D:/b"] }, { message: "about all", places: [] }, { message: "a list", places: [] },
    ]);
  });
});

describe("a folder of a removed account", () => {
  const old = { state: "not-opened" as const, type: "index", messages: 0, removedAccount: true };
  it("does not send the user to the mail server", () => {
    expect(folderStateText(row("a", old))).toBe("This is an old folder of an account that was removed from Thunderbird. No mail is on this computer.");
    expect(folderStateText(row("a", { ...old, state: "index-only", listedMessages: 3 }))).toBe("This is an old folder of an account that was removed from Thunderbird. It lists 3 messages, but none of its mail is on this computer.");
    expect(folderStateText(row("a", { ...old, removedAccount: false }))).toContain("on the mail server");
  });
});
