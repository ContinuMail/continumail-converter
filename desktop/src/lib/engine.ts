// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";
import { open, save } from "@tauri-apps/plugin-dialog";
import { parseEngineOutput, type VersionResult, type ScanResult } from "./parse";
import { parseScanLine } from "./scan";
import { parseDiscover } from "./discover";
import type { ConversionConfig, FileStat, DiscoverResult, ProfileEntry } from "./types";

export async function checkEngineVersion(): Promise<VersionResult> {
  const stdout = await invoke<string>("check_engine_version");
  const result = parseEngineOutput(stdout);
  if (result.kind !== "version") throw new Error("Expected a version response from the engine");
  return result;
}

export async function scanSample(): Promise<ScanResult> {
  const stdout = await invoke<string>("scan_sample");
  const result = parseEngineOutput(stdout);
  if (result.kind !== "scan") throw new Error("Expected a scan response from the engine");
  return result;
}

/** Run engine discovery on a Thunderbird profile / mail folder (one-shot). */
export async function discoverProfile(dir: string): Promise<DiscoverResult> {
  const stdout = await invoke<string>("discover_profile", { dir });
  return parseDiscover(stdout);
}

/** Scan arbitrary user-selected mbox paths. Spawns the sidecar via `start_scan`
 * and resolves from streamed events (NOT the Tauri command return). `onProgress`
 * receives advisory byte-progress; the Promise resolves with the final result.
 * Rejects (with the engine's stderr text when present) on nonzero exit, a
 * missing final result, or an invoke failure.
 *
 * Scan has no graceful cancel: if the user navigates away mid-scan the Promise stays
 * pending and its three listeners remain registered until the sidecar exits, at
 * which point cleanup() runs. (The useScan stage-guard drops any late progress
 * update, so a stale bar never leaks into Review/ScanError.) A wedged scan that
 * never exits can be force-cleared with `cancelScan()`, which hard-kills the
 * sidecar and frees the slot. */
export async function scan(
  paths: string[],
  onProgress?: (p: { bytes: number; totalBytes: number }) => void,
): Promise<ScanResult> {
  let result: ScanResult | null = null;
  let stderr = "";
  let unlistenLine: UnlistenFn | null = null;
  let unlistenStderr: UnlistenFn | null = null;
  let unlistenExit: UnlistenFn | null = null;
  const cleanup = () => {
    unlistenLine?.();
    unlistenStderr?.();
    unlistenExit?.();
    unlistenLine = null;
    unlistenStderr = null;
    unlistenExit = null;
  };

  return new Promise<ScanResult>((resolve, reject) => {
    Promise.all([
      listen<string>("scan://line", (e) => {
        const parsed = parseScanLine(e.payload);
        if (!parsed) return;
        if (parsed.type === "scanProgress") {
          onProgress?.({ bytes: parsed.bytes, totalBytes: parsed.totalBytes });
        } else {
          result = parsed.result;
        }
      }),
      listen<string>("scan://stderr", (e) => {
        stderr += e.payload;
      }),
      listen<number | null>("scan://exit", async (e) => {
        // Best-effort: yield one microtask so a `scan://line` handler already
        // queued ahead of this exit runs first. line/exit are separate Tauri
        // channels, so this is not a hard ordering guarantee — if no final result
        // was captured we fall back to the stderr / "no result" reject below
        // (a clean scan always emits its final line before exit).
        await Promise.resolve();
        cleanup();
        if (e.payload && e.payload !== 0) {
          reject(new Error(stderr.trim() || `The scan stopped unexpectedly (code ${e.payload}). Scan again.`));
        } else if (result) {
          resolve(result);
        } else {
          reject(new Error(stderr.trim() || "The scan stopped unexpectedly. Scan again."));
        }
      }),
    ])
      .then(([ul, us, ue]) => {
        // Register listeners BEFORE the sidecar starts so no early line is missed.
        unlistenLine = ul;
        unlistenStderr = us;
        unlistenExit = ue;
        return invoke<void>("start_scan", { paths });
      })
      .catch((err) => {
        cleanup();
        reject(err instanceof Error ? err : new Error(String(err)));
      });
  });
}

const MBOX_FILTER = [{ name: "mbox archives", extensions: ["mbox"] }];

/** Returns selected .mbox file paths (multi-select), or [] if cancelled. */
export async function pickMboxFiles(): Promise<string[]> {
  const result = await open({ multiple: true, directory: false, filters: MBOX_FILTER });
  if (result === null) return [];
  return Array.isArray(result) ? result : [result];
}

/** Returns a chosen folder path, or null if cancelled. */
export async function pickFolder(): Promise<string | null> {
  let defaultPath: string | undefined;
  try {
    const d = await invoke<string | null>("default_thunderbird_profiles_dir");
    defaultPath = d ?? undefined;
  } catch {
    defaultPath = undefined; // never block the picker on this
  }
  const result = await open({ multiple: false, directory: true, defaultPath });
  return typeof result === "string" ? result : null;
}

export function statFiles(paths: string[]): Promise<FileStat[]> {
  return invoke<FileStat[]>("stat_files", { paths });
}

/** Returns the chosen PST, or null if cancelled. */
export async function pickPst(): Promise<string | null> {
  const result = await open({ multiple: false, filters: [{ name: "Outlook PST", extensions: ["pst"] }] });
  return typeof result === "string" ? result : null;
}

/** Save dialog for the output .pst path, or null if cancelled. */
export async function pickOutputPst(): Promise<string | null> {
  const result = await save({ filters: [{ name: "Outlook PST", extensions: ["pst"] }] });
  return result ?? null;
}

/** Folder picker for a multi-account output directory, or null if cancelled. */
export async function pickOutputFolder(): Promise<string | null> {
  const result = await open({ multiple: false, directory: true });
  return typeof result === "string" ? result : null;
}

/** The exact Tauri invoke payload for a conversion run. expectedTotal is OMITTED
 * (not sent as undefined) when absent, so the Rust side receives None and the
 * engine counts on demand. Exported for unit testing the flag contract. */
export function buildStartConvertPayload(
  config: ConversionConfig,
  outputDir: string,
  expectedTotal?: number,
) {
  return expectedTotal === undefined
    ? { config, outputDir }
    : { config, outputDir, expectedTotal };
}

export function startConvert(
  config: ConversionConfig,
  outputDir: string,
  expectedTotal?: number,
): Promise<void> {
  // Tauri v2 auto-converts camelCase JS arg keys to snake_case Rust params, so
  // `outputDir`/`expectedTotal` map to `output_dir`/`expected_total`.
  return invoke<void>("start_convert", buildStartConvertPayload(config, outputDir, expectedTotal));
}

/** Runs the engine until it exits, and gives its exit code. */
export async function runEngine(
  args: Record<string, unknown>,
  on: { line: (line: string) => void; problem: (text: string) => void; started?: () => void },
): Promise<number | null> {
  const cleanup: UnlistenFn[] = [];
  try {
    cleanup.push(await listen("convert://kill-failed", () => on.problem("Unable to stop the engine. Wait for it to exit before opening the output.")));
    cleanup.push(await listen("convert://close-blocked", () => on.problem("Wait for this to finish or use Cancel before closing ContinuMail.")));
    cleanup.push(await listen<string>("convert://line", (event) => on.line(event.payload)));
    let finish!: (code: number | null) => void;
    const exited = new Promise<number | null>((resolve) => { finish = resolve; });
    cleanup.push(await listen<number | null>("convert://exit", (event) => finish(event.payload)));
    await invoke("start_convert", args);
    on.started?.();
    const code = await exited;
    // Allow a queued last line on the separate channel to arrive.
    await new Promise((resolve) => setTimeout(resolve, 50));
    return code;
  } finally {
    cleanup.forEach((stop) => stop());
  }
}

export function cancelConvert(): Promise<void> {
  return invoke<void>("cancel_convert");
}

/** Force-clears a wedged scan (hard-kills the sidecar and frees the slot) so a new scan can start. */
export function cancelScan(): Promise<void> {
  return invoke<void>("cancel_scan");
}

/** Keeps a partial result. The engine only accepts a folder that the last run returned. */
export function acceptOutput(partial: string): Promise<string[]> {
  return invoke<string[]>("accept_output", { partial });
}

export function openFolder(path: string): Promise<void> {
  return invoke<void>("open_folder", { path });
}

export function openJunkHelp(): Promise<void> {
  return invoke<void>("open_junk_help");
}

/** What the list shows about profiles that were found in a chosen folder. */
export async function describeProfiles(paths: string[]): Promise<ProfileEntry[]> {
  // Without the details the profiles can still be chosen.
  return invoke<ProfileEntry[]>("describe_profiles", { paths })
    .catch(() => paths.map((path) => ({ name: path, path, isDefault: false, accounts: [], convertible: true })));
}

/** List the Thunderbird profiles on this computer, also those of the Microsoft Store version. Resolves [] if none found; rejects on unexpected failure. */
export async function listThunderbirdProfiles(): Promise<ProfileEntry[]> {
  return invoke<ProfileEntry[]>("list_thunderbird_profiles");
}
