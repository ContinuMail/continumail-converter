// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

export interface IssueCount { code: string; origin: string; count: number }

/** What the engine says about a result, for both conversion directions. */
export interface OutcomeInfo {
  outcome: string | null;
  issues: IssueCount[];
  /** Folders of this run that hold a result which was not published. */
  partials: string[];
  /** Folders that an earlier run left behind. */
  leftovers: string[];
  report?: string;
  /** Only true when the source was damaged and the engine exited with code 3. */
  canAccept: boolean;
  /** The files the user chose to keep. They are still partial. */
  accepted: string[];
}

export const emptyOutcome: OutcomeInfo = {
  outcome: null, issues: [], partials: [], leftovers: [], canAccept: false, accepted: [],
};

const strings = (value: unknown): string[] =>
  Array.isArray(value) ? value.filter((v): v is string => typeof v === "string" && v !== "") : [];

/** Reads the outcome fields of a terminal event. */
export function readOutcome(event: object): OutcomeInfo {
  const e = event as Record<string, unknown>;
  const issues = Array.isArray(e.issues) ? e.issues : [];
  return {
    ...emptyOutcome,
    outcome: typeof e.outcome === "string" ? e.outcome : null,
    issues: issues.filter((i): i is IssueCount =>
      typeof i?.code === "string" && typeof i.origin === "string" && typeof i.count === "number"),
    partials: strings(e.partials ?? [e.partial]),
    leftovers: strings(e.leftovers),
    report: typeof e.report === "string" ? e.report : undefined,
  };
}

/** Success needs an outcome that says so. A missing or unknown one is not success. */
export function resultPhase(eventType: string, info: OutcomeInfo): "done" | "incomplete" {
  return eventType === "done" && (info.outcome === "complete" || info.outcome === "complete-with-limitations")
    ? "done" : "incomplete";
}

/** After the user kept the result in one folder. It stays partial, and so does the list of what is missing. */
export function markAccepted<T extends OutcomeInfo>(info: T, folder: string, outputs: string[]): T {
  return { ...info, partials: info.partials.filter((p) => p !== folder), accepted: [...info.accepted, ...outputs] };
}

export function mayAccept(info: OutcomeInfo, exitCode: number | null): boolean {
  return exitCode === 3 && info.outcome === "source-damaged" && info.partials.length > 0;
}

export function doneHeading(outcome: string | null, complete = "Conversion complete"): string {
  return outcome === "complete-with-limitations" ? "Converted with known limitations" : complete;
}

/** The engine saves the same report as .json and as readable text. */
export function textReport(path: string): string {
  return path.replace(/\.json$/, ".txt");
}

const ISSUES: Record<string, string> = {
  "address-changed": "Address differs from the source",
  "address-reconstruction-failed": "Sender or recipient has no internet address in the PST",
  "attachment-type-fallback": "Attachment type is invalid and was replaced by a general one",
  "charset-unsupported": "Text could not be read with its own character set",
  "content-changed": "Content differs from the source",
  "delivery-date-differs": "Mail has a second time of delivery, kept only in its internet headers",
  "html-decoding-fallback": "Text could not be read with its own character set",
  "item-class-unsupported": "Item type is not supported and was left out",
  "message-parse-failed": "Message could not be read",
  "message-read-failed": "Message could not be read",
  "message-unreadable": "Message could not be read",
  "message-size-limit": "Message is too large and was left out",
  "non-mail-folder-excluded": "Folder without mail was left out",
  "readback-mismatch": "The finished file does not match the source",
  "reply-entries-invalid": "Reply-To address could not be read",
  "rtf-body-converted": "Formatted text was converted from RTF",
  "special-item-partial": "Meeting, receipt or other special item was only partly converted",
  "stored-value-unverified": "Outlook and the original mail headers disagree",
};

/** An issue code in words. Unknown codes are shown as written, so a new one is never hidden. */
export function describeIssue(code: string): string {
  const words = code.replace(/-/g, " ");
  return ISSUES[code] ?? words.charAt(0).toUpperCase() + words.slice(1);
}
