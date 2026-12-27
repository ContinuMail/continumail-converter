// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { useCallback, useEffect, useRef, useState } from "react";
import { listen } from "@tauri-apps/api/event";
import { parseConvertLine, appendWarningCapped, convertExitError, type WarningItem } from "./convert";
import { startConvert } from "./engine";
import { checkSchemaVersion } from "./schema";
import { emptyOutcome, markAccepted, mayAccept, readOutcome, resultPhase, type OutcomeInfo } from "./outcome";
import type { ConversionConfig, ConvertEvent, EnrichmentSummary } from "./types";

export type ConvertPhase = "idle" | "running" | "done" | "incomplete" | "error" | "cancelled";

export interface TypeCounts { converted: number; total: number; skipped: number; warnings: number; }
const emptyCounts: TypeCounts = { converted: 0, total: 0, skipped: 0, warnings: 0 };

export interface ConvertState extends OutcomeInfo {
  phase: ConvertPhase;
  total: number;
  converted: number;
  skipped: number;
  warnings: number;
  bytes: number;
  startedAtMs: number | null;
  warningList: WarningItem[];
  currentFolder: string | null;
  outputs: string[];
  deleted: string[];
  unverified: string[];
  /** Why the app did not do what the user asked, while the engine still runs. */
  notice: string | null;
  outputDir: string;
  errorMessage: string | null;
  elapsedMs: number | null;
  enrichment: EnrichmentSummary | null;
  currentPhase: string | null;
  appointments: TypeCounts;
  tasks: TypeCounts;
  contacts: TypeCounts;
}

export const initialConvertState: ConvertState = {
  ...emptyOutcome,
  phase: "idle",
  total: 0,
  converted: 0,
  skipped: 0,
  warnings: 0,
  bytes: 0,
  startedAtMs: null,
  warningList: [],
  currentFolder: null,
  outputs: [],
  deleted: [],
  unverified: [],
  notice: null,
  outputDir: "",
  errorMessage: null,
  elapsedMs: null,
  enrichment: null,
  currentPhase: null,
  appointments: { ...emptyCounts },
  tasks: { ...emptyCounts },
  contacts: { ...emptyCounts },
};

export function reduceConvert(state: ConvertState, ev: ConvertEvent): ConvertState {
  // Only process events during an active run. This blocks both already-terminal
  // states AND a stray late event arriving after `reset()` (idle) — which would
  // otherwise wrongly flip idle → running.
  if (state.phase !== "running") return state;
  switch (ev.type) {
    case "started":
      return { ...state, phase: "running" };
    case "scan":
      return { ...state, total: ev.totalMessages };
    case "progress": {
      // Defensive: tolerate a missing/malformed bytes field (co-versioned CLI
      // makes this unlikely, but never poison state with NaN).
      const bytes = Number.isFinite(ev.bytes) ? ev.bytes : state.bytes;
      return {
        ...state,
        phase: "running",
        converted: ev.converted,
        total: ev.total,
        warnings: ev.warnings,
        skipped: ev.skipped,
        bytes,
        currentFolder: ev.currentFolder ?? state.currentFolder,
        currentPhase: ev.phase ?? state.currentPhase,
        appointments: { ...state.appointments,
          converted: ev.appointmentsConverted ?? state.appointments.converted,
          total: ev.appointmentsTotal ?? state.appointments.total },
        tasks: { ...state.tasks,
          converted: ev.tasksConverted ?? state.tasks.converted,
          total: ev.tasksTotal ?? state.tasks.total },
        contacts: { ...state.contacts,
          converted: ev.contactsConverted ?? state.contacts.converted,
          total: ev.contactsTotal ?? state.contacts.total },
      };
    }
    case "warning":
      return {
        ...state,
        warningList: appendWarningCapped(state.warningList, {
          source: ev.source,
          identifier: ev.identifier,
          reason: ev.reason,
        }),
      };
    case "done":
    case "incomplete": {
      const info = readOutcome(ev);
      return {
        ...state,
        ...info,
        phase: resultPhase(ev.type, info),
        converted: ev.converted,
        skipped: ev.skipped,
        warnings: ev.warnings,
        outputs: ev.outputs,
        elapsedMs: ev.elapsedMs,
        enrichment: ev.enrichment ?? null,
        appointments: { total: state.appointments.total,
          converted: ev.appointmentsConverted ?? 0, skipped: ev.appointmentsSkipped ?? 0, warnings: ev.appointmentWarnings ?? 0 },
        tasks: { total: state.tasks.total,
          converted: ev.tasksConverted ?? 0, skipped: ev.tasksSkipped ?? 0, warnings: ev.taskWarnings ?? 0 },
        contacts: { total: state.contacts.total,
          converted: ev.contactsConverted ?? 0, skipped: ev.contactsSkipped ?? 0, warnings: ev.contactWarnings ?? 0 },
      };
    }
    case "error":
      return {
        ...state,
        ...readOutcome(ev),
        phase: "error",
        errorMessage: ev.message,
        unverified: ev.unverifiedOutputs ?? [],
        outputs: (ev.outputs ?? []).filter((o) => !ev.unverifiedOutputs?.includes(o)),
      };
    case "cancelled":
      return {
        ...state,
        ...readOutcome(ev),
        phase: "cancelled",
        converted: ev.converted,
        skipped: ev.skipped,
        warnings: ev.warnings,
        deleted: ev.deleted,
        outputs: ev.outputs,
      };
    default:
      return state;
  }
}

/** What the exit code of the engine changes about a result. */
export function finishConvert(state: ConvertState, code: number | null): ConvertState {
  const message = convertExitError(code, state.phase === "running");
  if (message) return { ...state, phase: "error", errorMessage: message };
  if (state.phase === "done" && code !== 0) {
    return {
      ...state,
      phase: "error",
      errorMessage: "The engine reported completion but did not exit cleanly. Check the output before you use it.",
    };
  }
  if (state.phase === "incomplete" && mayAccept(state, code)) return { ...state, canAccept: true };
  return state;
}

/** Says only what the engine reported about the files. */
export function cancelledText(state: ConvertState): string {
  const text = [];
  if (state.deleted.length > 0) text.push(`${state.deleted.length === 1 ? "The unfinished file was" : `${state.deleted.length} unfinished files were`} deleted.`);
  if (state.partials.length > 0) text.push(`Files from this run were kept in ${state.partials.join(", ")}.`);
  if (state.outputs.length > 0) text.push(`${state.outputs.length} completed PST file${state.outputs.length === 1 ? " remains" : "s remain"} in the output folder.`);
  return text.join(" ") || "No PST file was saved.";
}

export function useConvert() {
  const [state, setState] = useState<ConvertState>(initialConvertState);
  const phaseRef = useRef<ConvertPhase>("idle");
  phaseRef.current = state.phase;
  const schemaWarnedRef = useRef(false);

  useEffect(() => {
    const unlistenLine = listen<string>("convert://line", (e) => {
      const ev = parseConvertLine(e.payload);
      if (!ev) return;
      if (!schemaWarnedRef.current) {
        schemaWarnedRef.current = true;
        const msg = checkSchemaVersion(ev.schemaVersion);
        if (msg) console.warn(`[mail2pst] ${msg}`);
      }
      setState((s) => reduceConvert(s, ev));
    });
    const unlistenExit = listen<number | null>("convert://exit", async (e) => {
      // Let a convert://line handler already queued ahead of this exit run first
      // (line/exit are separate channels, so ordering is best-effort). If the run
      // is still "running" at process exit, no terminal event was processed —
      // surface an error instead of hanging on the progress screen.
      await Promise.resolve();
      setState((s) => finishConvert(s, e.payload));
    });
    const notice = (event: string, text: string) => listen(event, () => setState((s) => (s.phase === "running" ? { ...s, notice: text } : s)));
    const unlistenClose = notice("convert://close-blocked", "Wait for the conversion to finish or use Cancel before closing ContinuMail.");
    const unlistenKill = notice("convert://kill-failed", "Unable to stop the engine. Wait for it to exit before opening the output.");
    return () => {
      unlistenClose.then((f) => f());
      unlistenKill.then((f) => f());
      unlistenLine.then((f) => f());
      unlistenExit.then((f) => f());
    };
  }, []);

  const start = useCallback(async (config: ConversionConfig, outputDir: string, expectedTotal?: number) => {
    schemaWarnedRef.current = false;
    setState({ ...initialConvertState, phase: "running", outputDir, startedAtMs: Date.now() });
    try {
      await startConvert(config, outputDir, expectedTotal);
    } catch (err) {
      const message = err instanceof Error ? err.message : String(err);
      setState((s) => ({ ...s, phase: "error", errorMessage: message }));
    }
  }, []);

  const reset = useCallback(() => setState(initialConvertState), []);

  const accepted = useCallback((folder: string, outputs: string[]) => setState((s) => markAccepted(s, folder, outputs)), []);

  return { state, start, reset, accepted };
}
