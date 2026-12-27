// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

export type Copy = { phase: "running" | "done" | "cancelled" | "error"; output?: string; error?: string; leftovers?: string[] };

/** The name that is offered for the copy. */
export const copyName = (input: string) => input.replace(/\.pst$/i, "") + " to share.pst";

export function copyLine(copy: Copy, line: string): Copy {
  if (copy.phase !== "running") return copy;
  let e;
  try {
    e = JSON.parse(line);
  } catch {
    return copy;
  }
  if (e?.command !== "clean-copy") return copy;
  switch (e.type) {
    case "done":
      return { phase: "done", output: e.outputs?.[0], ...(e.leftovers?.length && { leftovers: e.leftovers }) };
    case "cancelled":
      return { phase: "cancelled" };
    case "error":
      return { phase: "error", error: e.message };
    default:
      return copy;
  }
}

/** Nobody may give a file away because of a run that did not end well. */
export function finishCopy(copy: Copy, code: number | null): Copy {
  if (copy.phase === "running" || (copy.phase === "done" && code !== 0))
    return { phase: "error", error: `The engine stopped without a finished copy (exit ${code ?? "unknown"}). Do not give the file away.` };
  return copy;
}
