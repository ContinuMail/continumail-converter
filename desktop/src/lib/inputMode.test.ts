// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { describe, expect, it } from "vitest";
import { fileTabClickMode, isDiscoveryBackedMode, isFilesTabMode, isProfileTabMode, searchesByItself } from "./inputMode";
import { initialState } from "./useScan";

describe("input-mode predicates", () => {
  it("keeps folder trees on the files tab while treating them as discovery-backed", () => {
    expect(isFilesTabMode("folderTree")).toBe(true);
    expect(isProfileTabMode("folderTree")).toBe(false);
    expect(isDiscoveryBackedMode("folderTree")).toBe(true);
  });

  it("keeps installed profiles as the only profile-tab mode", () => {
    expect(isProfileTabMode("profile")).toBe(true);
    expect(isFilesTabMode("profile")).toBe(false);
    expect(isDiscoveryBackedMode("profile")).toBe(true);
    expect(isDiscoveryBackedMode("files")).toBe(false);
  });

  it("does not silently leave folder-tree mode when the highlighted files tab is clicked", () => {
    expect(fileTabClickMode("profile")).toBe("files");
    expect(fileTabClickMode("files")).toBe("files");
  });

  it("looks for Thunderbird without a click, but only once and not over a chosen folder", () => {
    expect(initialState().inputMode).toBe("profile");
    expect(searchesByItself("profile", false, 0)).toBe(true);
    expect(searchesByItself("profile", true, 0)).toBe(false);
    expect(searchesByItself("profile", false, 2)).toBe(false);
    expect(searchesByItself("files", false, 0)).toBe(false);
    expect(fileTabClickMode("folderTree")).toBe("folderTree");
  });
});
