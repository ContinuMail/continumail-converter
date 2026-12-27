// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
import { describe, expect, it } from "vitest";
import { folderLabel } from "./folderLabel";

describe("folderLabel", () => {
  it("does not show the number of a second folder with the same name", () => {
    expect(folderLabel(["Projects\u001f2", "Q1/Q2"])).toBe("Projects / Q1/Q2");
  });
});
