// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
import { describe, expect, it } from "vitest";
import { copyLine, copyName, finishCopy, type Copy } from "./cleanCopy";

const running: Copy = { phase: "running" };
const done = JSON.stringify({ type: "done", command: "clean-copy", outputs: ["D:\\out\\Mail to share.pst"], mailsCleaned: 3, bytesWiped: 640 });

describe("clean copy", () => {
  it("offers a name beside the PST", () => {
    expect(copyName("D:\\out\\Mail.pst")).toBe("D:\\out\\Mail to share.pst");
    expect(copyName("/mnt/out/Mail.pst")).toBe("/mnt/out/Mail to share.pst");
  });

  it("is finished only when the program says so and ends well", () => {
    expect(finishCopy(copyLine(running, done), 0)).toEqual({ phase: "done", output: "D:\\out\\Mail to share.pst" });
    expect(finishCopy(copyLine(running, done), 1).phase).toBe("error");
    expect(finishCopy(running, 0).phase).toBe("error");
  });

  it("shows why there is no copy", () => {
    expect(copyLine(running, JSON.stringify({ type: "done", command: "clean-copy", outputs: ["a"], leftovers: ["b"] })).leftovers).toEqual(["b"]);
    const error = JSON.stringify({ type: "error", command: "clean-copy", message: "The file exists." });
    expect(finishCopy(copyLine(running, error), 1)).toEqual({ phase: "error", error: "The file exists." });
    expect(finishCopy(copyLine(running, JSON.stringify({ type: "cancelled", command: "clean-copy" })), 2).phase).toBe("cancelled");
  });

  it("does not take the lines of another command", () => {
    expect(copyLine(running, JSON.stringify({ type: "done", command: "export" }))).toBe(running);
    expect(copyLine(running, "no json")).toBe(running);
  });
});
