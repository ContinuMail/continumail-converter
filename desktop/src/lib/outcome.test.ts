// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { describe, expect, it } from "vitest";
import { describeIssue, markAccepted, readOutcome, textReport } from "./outcome";
import { cancelledText, finishConvert, initialConvertState, reduceConvert } from "./useConvert";
import { parseConvertLine, splitPath, deriveOutputTarget } from "./convert";
import { exportLine, finishExport, initialRun } from "./pstExport";
import { stepIndexForPhase } from "./steps";

const partial = "D:\\out\\Mail.partial-0123456789abcdef0123456789abcdef";
const running = { ...initialConvertState, phase: "running" as const };
const damaged = {
  type: "incomplete", outcome: "source-damaged", converted: 9, skipped: 1, warnings: 1, outputs: [], elapsedMs: 5,
  partial, partials: [partial], leftovers: [], report: "D:\\out\\conversion-report.json",
  issues: [{ code: "message-unreadable", origin: "source", count: 1 }],
};
const convert = (event: object) => reduceConvert(running, parseConvertLine(JSON.stringify(event))!);
const exported = (event: object) => exportLine(initialRun, JSON.stringify({ command: "export", ...event }));

describe("results that are not complete", () => {
  it("incomplete event with code 3 shows accept", () => {
    const state = convert(damaged);
    expect(state).toMatchObject({ phase: "incomplete", canAccept: false, partials: [partial], issues: damaged.issues });
    expect(finishConvert(state, 3)).toMatchObject({ phase: "incomplete", canAccept: true });
    expect(finishExport(exported({ ...damaged, partials: undefined }), 3, "x")).toMatchObject({
      phase: "incomplete", canAccept: true, partials: [partial],
    });
  });

  it("code 4 has no accept", () => {
    for (const outcome of ["incomplete", "source-damaged"]) {
      expect(finishConvert(convert({ ...damaged, outcome }), 4)).toMatchObject({ phase: "incomplete", canAccept: false });
      expect(finishExport(exported({ ...damaged, outcome }), 4, "x")).toMatchObject({ phase: "incomplete", canAccept: false });
    }
    expect(finishConvert(convert({ ...damaged, outcome: "incomplete" }), 3).canAccept).toBe(false);
    expect(finishConvert(convert({ ...damaged, partial: null, partials: [] }), 3).canAccept).toBe(false);
  });

  it("code 3 without a terminal event is an error", () => {
    const state = finishConvert(running, 3);
    expect(state).toMatchObject({ phase: "error", canAccept: false });
    expect(state.errorMessage).toContain(".partial-");
    expect(finishExport(initialRun, 3, "x")).toMatchObject({ phase: "error", canAccept: false });
  });

  it("warnings alone never show plain success when outcome is not complete", () => {
    for (const outcome of [undefined, "incomplete", "source-damaged", "something-new"]) {
      const event = { ...damaged, type: "done", outcome, skipped: 0 };
      expect(convert(event).phase).toBe("incomplete");
      expect(exported(event).phase).toBe("incomplete");
    }
    for (const outcome of ["complete", "complete-with-limitations"]) {
      expect(convert({ ...damaged, type: "done", outcome })).toMatchObject({ phase: "done", outcome });
      expect(exported({ ...damaged, type: "done", outcome })).toMatchObject({ phase: "done", outcome });
    }
  });

  it("does not call a conversion done when the engine did not exit cleanly", () => {
    const done = convert({ ...damaged, type: "done", outcome: "complete" });
    expect(finishConvert(done, 0)).toBe(done);
    expect(finishConvert(done, 1).phase).toBe("error");
    expect(finishConvert(done, null).phase).toBe("error");
  });

  it("cancelled text names the partial folder", () => {
    const cancelled = { type: "cancelled", deleted: [], outputs: [], converted: 5, skipped: 0, warnings: 0 };
    const kept = cancelledText(convert({ ...cancelled, partial, partials: [partial] }));
    expect(kept).toContain(partial);
    expect(kept).not.toContain("deleted");
    expect(cancelledText(convert(cancelled))).not.toContain("deleted");
    expect(cancelledText(convert({ ...cancelled, deleted: ["D:\\out\\Mail.pst"] }))).toContain("deleted");
  });

  it("keeps the folders that an error names, and does not say that withheld mail was saved", () => {
    const error = { type: "error", message: "boom", fatal: true, partial, leftovers: ["D:\\out\\old"], outputs: [] };
    expect(convert({ ...error, partials: [partial] })).toMatchObject({ partials: [partial], leftovers: ["D:\\out\\old"] });
    expect(exported({ ...error, outputPreserved: true })).toMatchObject({ partials: [partial], preserved: false });
  });

  it("reads only well-formed issues", () => {
    expect(readOutcome({ issues: [null, { code: 1 }, damaged.issues[0]], partials: "x", leftovers: [2] })).toMatchObject({
      issues: damaged.issues, partials: [], leftovers: [],
    });
  });

  it("moves a kept folder and leaves the others to accept", () => {
    const info = { ...finishConvert(convert({ ...damaged, partials: [partial, "D:\\out\\B"] }), 3) };
    expect(markAccepted(info, partial, ["D:\\out\\Mail (partial).pst"])).toMatchObject({
      phase: "incomplete", partials: ["D:\\out\\B"], accepted: ["D:\\out\\Mail (partial).pst"], canAccept: true, issues: damaged.issues,
    });
  });

  it("says in words why something is missing", () => {
    expect(describeIssue("message-unreadable")).toBe("Message could not be read");
    expect(describeIssue("some-new-code")).toBe("Some new code");
    expect(textReport("D:\\out\\conversion-report.json")).toBe("D:\\out\\conversion-report.txt");
  });

  it("shows the last step", () => expect(stepIndexForPhase(["Convert", "Done"], "incomplete")).toBe(1));
});

describe("a file in the root of a drive", () => {
  it.each([["D:\\Mail.pst", "D:\\"], ["D:/Mail.pst", "D:/"], ["/Mail.pst", "/"], ["D:\\out\\Mail.pst", "D:\\out"]])("%s", (path, dir) => {
    expect(splitPath(path)).toEqual({ dir, base: "Mail.pst", stem: "Mail" });
    expect(deriveOutputTarget(path)).toEqual({ outputDir: dir, pstName: "Mail" });
  });
});
