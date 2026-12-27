// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { splitPath } from "./convert";
import { emptyOutcome, mayAccept, readOutcome, resultPhase, type OutcomeInfo } from "./outcome";

/** The count is that of the mail. Null when it cannot be read. */
export type Folder = {
  id: number;
  path: string[];
  count: number | null;
  contacts?: number;
  appointments?: number;
  tasks?: number;
};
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

const KINDS = ["contacts", "appointments", "tasks"] as const;

/** "3 messages, 1 contact". A folder without anything else shows its messages, also when there are none. */
export function contentText(f: Folder): string {
  const parts = KINDS.flatMap((kind) => (f[kind] ? [counted(f[kind], kind)] : []));
  return f.count !== 0 || !parts.length ? [f.count === null ? "Unknown" : counted(f.count, "messages"), ...parts].join(", ") : parts.join(", ");
}

const counted = (n: number, kind: string) => `${n.toLocaleString()} ${n === 1 ? kind.slice(0, -1) : kind}`;

/** Contacts, appointments and tasks in the chosen folders. */
export function selectedItems(folders: Folder[], ids: Set<number>) {
  return folders.filter((f) => ids.has(f.id)).reduce((sum, f) => sum + KINDS.reduce((n, kind) => n + (f[kind] ?? 0), 0), 0);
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
  /** Flags of mail that are now tasks in a file of their own. */
  followUpTasks: number;
  contacts: number;
  /** A series is one. */
  appointments: number;
  tasks: number;
  /** What became of the original form that the PST keeps. */
  originals?: { returnedExactly: number; changedSinceImport: number; withoutOriginal: number; damaged?: number };
  /** For each kind of signature how many mails have which result. */
  signatures?: Record<string, Record<string, number>>;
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
  followUpTasks: 0,
  contacts: 0,
  appointments: 0,
  tasks: 0,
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
        followUpTasks: Number(e.followUpTasks) || 0,
        contacts: Number(e.contactsExported) || 0,
        appointments: Number(e.appointmentsExported) || 0,
        tasks: Number(e.tasksExported) || 0,
        originals: e.originals,
        signatures: e.signatures,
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

const SIGNATURES: Record<string, string> = { smime: "S/MIME", pgp: "PGP", dkim: "DKIM" };

/** A line for each kind. Mail that came back exactly can still have a bad signature, and one without a key is not called good. */
export function signatureText({ signatures }: Run): string[] {
  return Object.entries(SIGNATURES).flatMap(([kind, name]) => {
    const n = signatures?.[kind];
    if (!n) return [];
    const parts = [
      n.verified && `${n.verified.toLocaleString()} ${n.verified === 1 ? "matches" : "match"} the content`,
      n.cannotBeChecked && `${n.cannotBeChecked.toLocaleString()} cannot be checked`,
      n.invalidBefore && `${n.invalidBefore.toLocaleString()} did not match before the conversion either`,
      n.changedInOutlook && `${n.changedInOutlook.toLocaleString()} no longer ${n.changedInOutlook === 1 ? "matches because you edited the mail" : "match because you edited the mails"}`,
      n.brokenByConversion && `${n.brokenByConversion.toLocaleString()} no longer ${n.brokenByConversion === 1 ? "matches" : "match"} because the PST does not have the mail as it was signed`,
    ].filter(Boolean);
    return parts.length ? [`${name} signatures: ${parts.join(", ")}.`] : [];
  });
}

/** What was exported beside the mail, and what is special about the calendars. */
export function itemsText({ contacts, appointments, tasks, preserved }: Run): string[] {
  const parts = Object.entries({ contacts, appointments, tasks }).flatMap(([kind, n]) => (n ? [counted(n, kind)] : []));
  if (!parts.length) return [];
  return [
    `${parts.join(", ")} written.`,
    ...(preserved && appointments + tasks > 0
      ? [
          "Thunderbird opens the calendars where they are, in the folder “Calendars” of this export, so keep that folder. If you want them in a calendar " +
            "of your own instead, choose Tools > Import, Import from a file, Import Calendars, and pick the .ics files.",
        ]
      : []),
  ];
}

/** Nothing for a PST that never had originals. */
export function originalsText({ originals }: Run): string {
  if (!originals || originals.returnedExactly + originals.changedSinceImport + (originals.damaged ?? 0) === 0) return "";
  const { returnedExactly: same, changedSinceImport: edited, withoutOriginal: none, damaged } = originals;
  return [
    same && `${same.toLocaleString()} came back exactly as ${same === 1 ? "it was" : "they were"} before the conversion to Outlook.`,
    edited && `${edited.toLocaleString()} ${edited === 1 ? "was edited in Outlook, so your edit was" : "were edited in Outlook, so your edits were"} exported.`,
    damaged && `${damaged.toLocaleString()} had a damaged original in the PST, so ${damaged === 1 ? "it was" : "they were"} made from what Outlook shows.`,
    none && `${none.toLocaleString()} had no original form in the PST.`,
  ].filter(Boolean).join(" ");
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
