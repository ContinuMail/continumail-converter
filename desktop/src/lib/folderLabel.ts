// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

/** A folder path for the screen. A second folder with the same name has a number behind U+001F, which is not part of its name. */
export function folderLabel(path: readonly string[]): string {
  return path.map((name) => name.split("\u001f")[0]).join(" / ");
}
