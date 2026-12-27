// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { describe, expect, it } from "vitest";
import { followUpHelp } from "./outcome";
import { contentText, itemsText, selectedItems, signatureText, originalsText, readPreview, selectedTotal, exportPath, initialRun, exportLine, finishExport } from "./pstExport";

const folders = [
  { id: 1, path: ["A", "Inbox"], count: 2 },
  { id: 2, path: ["B", "Inbox"], count: null },
];
const preview = { type: "preview", command: "export", stamp: "sample", folders, warnings: [] };
const line = (type: string, props = {}) => JSON.stringify({ command: "export", type, ...props });

describe("PST export", () => {
  it("identifies the sibling staging directory after interruption", () => {
    const result = finishExport(initialRun, null, "/mail/archive");
    expect(result.phase).toBe("error");
    expect(result.error).toContain("/mail/archive.partial-*");
  });

  it.each([1, null])("checks the process exit after done (%s)", (code) => {
    const done = exportLine(initialRun, line("done", { outcome: "complete" }));
    expect(finishExport(done, 0, "/mail")).toBe(done);
    expect(finishExport(done, code, "/mail")).toMatchObject({ phase: "error", preserved: true });
  });

  it("uses IDs even for identical folder names and keeps unknown totals distinct from zero", () => {
    const parsed = readPreview(JSON.stringify(preview));
    expect(selectedTotal(parsed.folders, new Set([1]))).toBe(2);
    expect(selectedTotal(parsed.folders, new Set([2]))).toBeNull();
    expect(selectedTotal(parsed.folders, new Set())).toBe(0);
  });
  it("rejects invalid or incomplete previews", () => {
    expect(() => readPreview("{}")).toThrow();
    expect(() => readPreview(JSON.stringify({ ...preview, folders: [{}] }))).toThrow();
  });
  it("creates a subfolder under the chosen parent", () => {
    expect(exportPath("C:\\", "D:\\Archive 1.pst")).toBe("C:\\Archive 1-mbox");
    expect(exportPath("/tmp/", "mail.test.pst")).toBe("/tmp/mail.test-mbox");
  });
  it("keeps warnings and skips separate and uses authoritative final counts", () => {
    const warned = exportLine(initialRun, line("warning", { message: "missing" }));
    const skipped = exportLine(warned, line("skipped", { folderPath: "Inbox", reason: "bad" }));
    expect(skipped).toMatchObject({ skipped: 1, warnings: 1 });
    const done = exportLine(
      skipped,
      line("done", { outcome: "complete", messagesExported: 7, warnings: 2, skipped: 1, report: "x.json" }),
    );
    expect(done).toMatchObject({ phase: "done", written: 7, warnings: 2, preserved: true });
    expect(exportLine(done, line("progress"))).toBe(done);
  });
  it("distinguishes report failures after publication from cancellation", () => {
    expect(exportLine(initialRun, line("error", { outputPreserved: true }))).toMatchObject({
      phase: "error",
      preserved: true,
    });
    expect(exportLine(initialRun, line("cancelled")).phase).toBe("cancelled");
    expect(exportLine(initialRun, '{"type":"done"}')).toBe(initialRun);
  });
});

describe("follow-up tasks", () => {
  it("counts them from the result and says how to import and undo them", () => {
    const run = exportLine(initialRun, JSON.stringify({ type: "done", command: "export", outcome: "complete", issues: [], messagesExported: 3, skipped: 0, warnings: 0, followUpTasks: 2 }));
    expect(run.followUpTasks).toBe(2);
    expect(originalsText(run)).toBe("");
  });

  it("never calls a signature good without a check", () => {
    const text = (signatures?: object) => signatureText(exportLine(initialRun, JSON.stringify({ type: "done", command: "export", outcome: "complete", issues: [], messagesExported: 9, skipped: 0, warnings: 0, signatures })));
    const none = { verified: 0, cannotBeChecked: 0, invalidBefore: 0, changedInOutlook: 0, brokenByConversion: 0 };
    expect(text()).toEqual([]);
    expect(text({})).toEqual([]);
    expect(text({ smime: { ...none, verified: 2, invalidBefore: 1 }, dkim: { ...none, cannotBeChecked: 4, changedInOutlook: 1, brokenByConversion: 3 } })).toEqual([
      "S/MIME signatures: 2 match the content, 1 did not match before the conversion either.",
      "DKIM signatures: 4 cannot be checked, 1 no longer matches because you edited the mail, 3 no longer match because the PST does not have the mail as it was signed.",
    ]);
  });

  it("says how much mail came back exactly as it was, and how much could not", () => {
    const text = (originals: object) => originalsText(exportLine(initialRun, JSON.stringify({ type: "done", command: "export", outcome: "complete", issues: [], messagesExported: 9, skipped: 0, warnings: 0, originals })));
    expect(text({ returnedExactly: 0, changedSinceImport: 0, withoutOriginal: 9 })).toBe("");
    expect(text({ returnedExactly: 6, changedSinceImport: 1, withoutOriginal: 2 })).toBe(
      "6 came back exactly as they were before the conversion to Outlook. 1 was edited in Outlook, so your edit was exported. 2 had no original form in the PST.");
    expect(text({ returnedExactly: 1, changedSinceImport: 2, withoutOriginal: 0 })).toBe(
      "1 came back exactly as it was before the conversion to Outlook. 2 were edited in Outlook, so your edits were exported.");
    expect(followUpHelp(2)).toContain("2 follow-up flags are tasks");
    expect(followUpHelp(1)).toContain("One follow-up flag is a task");
    expect(followUpHelp(1)).toContain("Delete that calendar to undo it");
  });
});

describe("contacts, appointments and tasks", () => {
  const folder = { id: 1, path: ["Calendar"], count: 0, contacts: 0, appointments: 1, tasks: 1200 };

  it("says what a folder has", () => {
    expect(contentText(folder)).toBe(`1 appointment, ${(1200).toLocaleString()} tasks`);
    expect(contentText({ ...folder, count: 2 })).toMatch(/^2 messages, 1 appointment/);
    expect(contentText({ id: 2, path: ["Inbox"], count: 0 })).toBe("0 messages");
    expect(contentText({ id: 2, path: ["Inbox"], count: null, contacts: 1 })).toBe("Unknown, 1 contact");
    expect(selectedItems([folder, { ...folder, id: 2 }], new Set([2]))).toBe(1201);
  });

  it("explains the calendars only when there are some and the export is there", () => {
    const line = (o: object) => JSON.stringify({ command: "export", type: "done", outcome: "complete", messagesExported: 0, skipped: 0, warnings: 0, ...o });
    expect(itemsText(exportLine(initialRun, line({ contactsExported: 1 })))).toEqual(["1 contact written."]);
    expect(itemsText(exportLine(initialRun, line({ appointmentsExported: 2, tasksExported: 1 })))).toHaveLength(2);
    expect(itemsText(exportLine(initialRun, line({ type: "incomplete", outcome: "incomplete", appointmentsExported: 2 })))).toEqual(["2 appointments written."]);
    expect(itemsText(exportLine(initialRun, line({})))).toEqual([]);
  });
});
