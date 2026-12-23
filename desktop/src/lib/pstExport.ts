// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { splitPath } from "./convert";
import { emptyOutcome, mayAccept, readOutcome, resultPhase, type OutcomeInfo } from "./outcome";

export type Folder = { id: number; path: string[]; count: number | null };
export type Preview = { stamp: string; warnings: string[]; folders: Folder[] };

export function readPreview(json: string): Preview {
  const p = JSON.parse(json);
  if (
    p.type !== "preview" ||
    p.command !== "export" ||
    !p.stamp ||
    !Array.isArray(p.warnings) ||
    !Array.isArray(p.folders) ||
    !p.folders.every(
      (f: Folder) =>
        Number.isInteger(f.id) &&
        Array.isArray(f.path) &&
        f.path.length &&
        f.path.every((s) => typeof s === "string") &&
        (f.count === null || (Number.isInteger(f.count) && f.count >= 0)),
    )
  ) {
    throw new Error("Unexpected PST preview. Check the bundled engine version.");
  }
  return p;
}

export function selectedTotal(folders: Folder[], ids: Set<number>) {
  let count = 0;
  for (const f of folders) {
    if (!ids.has(f.id)) continue;
    if (f.count === null) return null;
    count += f.count;
  }
  return count;
}

export function exportPath(parent: string, input: string) {
  if (!parent || !input) return "";
  const sep = parent.includes("\\") ? "\\" : "/";
  return parent.replace(/[/\\]+$/, "") + sep + splitPath(input).stem + "-mbox";
}

export type Run = OutcomeInfo & {
  phase: "running" | "done" | "incomplete" | "cancelled" | "error";
  written: number;
  skipped: number;
  warnings: number;
  folder: string;
  details: string[];
  error?: string;
  preserved?: boolean;
};

export const initialRun: Run = {
  ...emptyOutcome,
  phase: "running",
  written: 0,
  skipped: 0,
  warnings: 0,
  folder: "",
  details: [],
};

export function exportLine(run: Run, line: string): Run {
  if (run.phase !== "running") return run;
  let e;
  try {
    e = JSON.parse(line);
  } catch {
    return run;
  }
  if (e?.command !== "export") return run;
  switch (e.type) {
    case "progress":
      return { ...run, written: e.messagesExported, folder: e.currentFolder };
    case "warning":
    case "skipped": {
      const skipped = e.type === "skipped";
      const detail = skipped ? e.folderPath + " — " + e.reason : e.message;
      return {
        ...run,
        warnings: run.warnings + Number(!skipped),
        skipped: run.skipped + Number(skipped),
        details: [detail, ...run.details.slice(0, 19)],
      };
    }
    case "done":
    case "incomplete": {
      const info = readOutcome(e);
      const phase = resultPhase(e.type, info);
      return {
        ...run,
        ...info,
        phase,
        written: e.messagesExported,
        skipped: e.skipped,
        warnings: e.warnings,
        preserved: phase === "done",
      };
    }
    case "cancelled":
      return { ...run, ...readOutcome(e), phase: "cancelled" };
    case "error":
      // A withheld export was preserved in its own folder, not in the output folder.
      return { ...run, ...readOutcome(e), phase: "error", error: e.message, preserved: !!e.outputPreserved && !e.partial };
    default:
      return run;
  }
}

export function finishExport(run: Run, code: number | null, output: string): Run {
  if (run.phase === "running") {
    return {
      ...run,
      phase: "error",
      error: `Engine stopped without a result (exit ${code ?? "unknown"}). Check ${output} and sibling folders named ${output}.partial-* for private mail before retrying.`,
    };
  }
  if (run.phase === "done" && code !== 0) {
    return {
      ...run,
      phase: "error",
      error: "The engine reported completion but did not exit cleanly. Verify the exported mail.",
    };
  }
  if (run.phase === "incomplete" && mayAccept(run, code)) return { ...run, canAccept: true };
  return run;
}
