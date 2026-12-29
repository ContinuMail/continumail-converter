// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { describe, expect, it } from "vitest";
import { describeIssue, keepable, markAccepted, readOutcome, textReport } from "./outcome";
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

  // Mail that Thunderbird did not download is no failure of the conversion.
  const missing = {
    ...damaged, outcome: "incomplete", partials: [partial, "D:\\out\\B"], acceptablePartials: [partial],
    unavailable: { messages: 37, foldersUnknown: 1, accountsUnknown: 0 }, conversionErrors: 0,
  };

  it("lets the user keep what is not complete only because mail is not on this computer", () => {
    const state = convert(missing);
    expect(state).toMatchObject({ canAccept: false, unavailable: missing.unavailable, conversionErrors: 0 });
    const kept = finishConvert(state, 4);
    expect(kept).toMatchObject({ phase: "incomplete", canAccept: true });
    expect(keepable(kept)).toEqual([partial]);
    expect(keepable(markAccepted(kept, partial, ["x"]))).toEqual([]);
    for (const code of [0, 1, 3, null]) expect(finishConvert(state, code).canAccept).toBe(false);
    expect(finishConvert(convert({ ...missing, acceptablePartials: [] }), 4).canAccept).toBe(false);
  });

  it("does not make up a count that the engine did not send", () => {
    expect(convert(damaged)).toMatchObject({ unavailable: null, conversionErrors: null });
    expect(convert({ ...missing, unavailable: { messages: "37" }, conversionErrors: "0" })).toMatchObject({ unavailable: null, conversionErrors: null });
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
    expect(describeIssue("reminder-clock-change", "destination")).toContain("more than 20 years from now");
    expect(describeIssue("reminder-clock-change", "converter")).not.toContain("20 years");
    const passed = describeIssue("reminder-not-shown", "destination"), far = describeIssue("reminder-not-shown", "converter");
    expect(passed).toContain("has passed");
    expect(far).toContain("more than a month");
    expect(passed + far).not.toContain("flag");       // a reminder can be on a mail without a flag
    expect(describeIssue("message-unreadable", "destination")).toBe("Message could not be read");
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

describe("the words for an issue", () => {
  // Words with a hyphen in the C# source that are no issue codes.
  const other = new Set(`at-due euc-jp euc-kr iso-8859-10 iso-8859-14 iso-8859-16 iso-8859-6-e iso-8859-6-i iso-8859-7 iso-8859-8 iso-8859-8-e iso-ir-157 windows-31j x-assistant x-callback x-primary x-radio x-telex x-cp1252 x-cp1253 x-cp1254 x-cp1255 x-cp1256 x-cp1257 x-cp1258 x-mac-cyrillic x-mac-roman x-unicode20utf8
    access-type attached-message awaiting-acceptance calendar-data calendar-main-in-composite certs-only clean-copy content-location delivers-elsewhere delivery-status disposition-notification report-type
    company-confidential complete-with-limitations compressed-data conversion-report creation-date directory-rel enveloped-data evictable-leaf-dominant
    end-zone external-body flat-mbox index-only iso-8859-1 local-folders message-id modification-date no-folder non-urgent not-opened not-read not-found not-mbox octet-stream pgp-signature skipped-end skipped-start pinned-dominant quoted-printable
    sans-serif start-info signed-data skipped-conflict skipped-invalid-name skipped-no-colour smime-type main-number x-vcard source-damaged thunderbird-mab
    thunderbird-profile thunderbird-sqlite thunderbird-store-root us-ascii utf-16 utf-7 utf-8 would-add x-moz-deleted x-pkcs7-mime
    x-uuencode`.split(/\s+/));
  const sources = import.meta.glob(["../../../src/Mail2Pst.C*/**/*.cs", "!**/obj/**", "!**/bin/**"], { query: "?raw", import: "default", eager: true }) as Record<string, string>;

  it("exist for every code in the program", () => {
    const codes = new Set(Object.values(sources).flatMap((text) => [...text.matchAll(/"([a-z]+(?:-[a-z0-9]+)+)"/g)].map((m) => m[1])));
    expect(codes.size).toBeGreaterThan(150);
    const missing = [...codes].filter((code) => !other.has(code) && describeIssue(code) === fallback(code));
    expect(missing).toEqual([]);
  });

  it("exist for everything that is found in a profile", () => {
    const codes = new Set(Object.values(sources).flatMap((text) => [...text.matchAll(/Discovery(?:Warning|Skipped)\(\s*"([a-z-]+)"/g)].map((m) => "profile-" + m[1])));
    codes.delete("profile-metadata-files-skipped"); // never reported
    expect(codes.size).toBeGreaterThan(12);
    expect([...codes].filter((code) => describeIssue(code) === fallback(code))).toEqual([]);
    expect(describeIssue("profile-orphan-msf")).not.toContain("server"); // also a local folder that lost its mail
  });

  const fallback = (code: string) => code.charAt(0).toUpperCase() + code.slice(1).replace(/-/g, " ");
});
