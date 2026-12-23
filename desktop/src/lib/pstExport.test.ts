// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { describe, expect, it } from "vitest";
import { readPreview, selectedTotal, exportPath, initialRun, exportLine, finishExport } from "./pstExport";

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
