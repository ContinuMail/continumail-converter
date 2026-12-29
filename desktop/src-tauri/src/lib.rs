// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

mod profiles;

use serde::Serialize;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, Instant};
use tauri::path::BaseDirectory;
use tauri::{AppHandle, Emitter, Manager, State};
use tauri_plugin_opener::OpenerExt;
use tauri_plugin_shell::process::{CommandChild, CommandEvent};
use tauri_plugin_shell::ShellExt;

// One in-flight sidecar run: the child handle (for cancel/kill), the per-run temp file to
// clean up, and the spawn instant used to identify the run for cancel-kill escalation.
struct RunningChild {
    child: Option<CommandChild>,
    temp_path: PathBuf,
    started_at: Instant,
}

// Holds the single in-flight conversion. Lock only briefly — never across an .await.
#[derive(Default)]
struct ConvertState(Mutex<Option<RunningChild>>);

// Holds the single in-flight scan. Lock only briefly — never across an .await.
#[derive(Default)]
struct ScanState(Mutex<Option<RunningChild>>);

/// The folders of the last run that the engine lets the user keep. Only these can be accepted, each once.
#[derive(Default)]
struct AcceptState(Mutex<Vec<String>>);

impl AcceptState {
    fn set(&self, folders: Option<Vec<String>>) {
        *self.0.lock().unwrap() = folders.unwrap_or_default();
    }
    fn take(&self, folder: &str) -> bool {
        let mut folders = self.0.lock().unwrap();
        let found = folders.iter().position(|f| f == folder);
        found.map(|at| folders.remove(at)).is_some()
    }
    fn give_back(&self, folder: String) {
        self.0.lock().unwrap().push(folder);
    }
}

/// The folders of an engine line that the user can keep, with the exit code that must follow, or None for any other line.
/// Code 3: the source was damaged. Code 4: an output misses only mail that is not on this computer, or notes of Outlook.
fn acceptable_partials(line: &str) -> Option<(i32, Vec<String>)> {
    let event: serde_json::Value = serde_json::from_str(line).ok()?;
    if event["type"] != "incomplete" {
        return None;
    }
    let (code, list) = match event["outcome"].as_str()? {
        "source-damaged" => (3, &event["partials"]),
        "incomplete" => (4, &event["acceptablePartials"]),
        _ => return None,
    };
    let folders: Vec<String> = match list.as_array() {
        Some(list) => list.iter().filter_map(|f| f.as_str().map(String::from)).collect(),
        None if code == 3 => event["partial"].as_str().map(String::from).into_iter().collect(),
        None => Vec::new(),
    };
    (!folders.is_empty()).then_some((code, folders))
}

fn accept_args(partial: &str) -> Vec<String> {
    vec!["accept".into(), "--partial".into(), partial.into()]
}

/// The files the engine published, or the reason why it refused.
fn accept_result(success: bool, stdout: &str, stderr: &str) -> Result<Vec<String>, String> {
    if !success {
        let reason = stderr.trim();
        return Err(if reason.is_empty() { "The output was not accepted.".into() } else { reason.into() });
    }
    stdout
        .lines()
        .filter_map(|line| serde_json::from_str::<serde_json::Value>(line).ok())
        .filter(|event| event["type"] == "accepted")
        .find_map(|event| serde_json::from_value(event["outputs"].clone()).ok())
        .ok_or_else(|| "The engine did not say where the output is. Check the output folder.".into())
}

// Drain every complete (newline-terminated) line from `buf`, returning each with
// trailing CR/LF stripped and empty lines skipped. Any trailing partial line is
// left in `buf` for the next chunk. Used by both the scan and convert readers so
// a JSON record that spans or batches across Stdout events is never dropped.
fn drain_lines(buf: &mut String) -> Vec<String> {
    let mut out = Vec::new();
    while let Some(nl) = buf.find('\n') {
        let line: String = buf.drain(..=nl).collect();
        let line = line.trim_end_matches(|c| c == '\r' || c == '\n').to_string();
        if !line.is_empty() {
            out.push(line);
        }
    }
    out
}

// The exact CLI argument vector for a streaming scan. The GUI ALWAYS passes
// `--progress` (the Rust reader consumes the advisory `scanProgress` lines plus
// the final authoritative `scan` object). Pure + unit-tested so the contract the
// sidecar is invoked with can't drift silently.
// Scan inputs are handed to the engine via a temp file (--input-list) rather than
// one --input argument per path: a Thunderbird profile can hold hundreds of mail
// folders, and per-path args blew past the Windows 32,767-char CreateProcess limit
// ("os error 206", GitHub issue #66).
fn scan_args(input_list_path: &str) -> Vec<String> {
    vec![
        "scan".into(),
        "--input-list".into(),
        input_list_path.into(),
        "--progress".into(),
        "--keep-going".into(),
    ]
}

/// The --input-list file body: one path per line, read verbatim by the CLI. The
/// line-based format cannot represent a path containing a newline — fine here
/// because Windows (the only GUI platform) forbids newlines in file names.
fn scan_input_list_content(paths: &[String]) -> String {
    let mut content = paths.join("\n");
    content.push('\n');
    content
}

// A unique temp-file path (`continumail-<kind>-<pid>-<nanos><ext>`): the per-run
// name avoids collisions with stale files / a second app instance. Shared by
// start_scan (input list) and start_convert (config).
fn unique_temp_path(kind: &str, ext: &str) -> std::path::PathBuf {
    let unique = format!(
        "{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0)
    );
    std::env::temp_dir().join(format!("continumail-{kind}-{unique}{ext}"))
}

/// Remove a per-run temp file, ignoring a missing file. Idempotent: the reader (normal exit),
/// the cancel/escalation paths, and the app-exit handler can each try to remove the same path
/// and race — a double remove is harmless.
fn remove_temp_file(path: &Path) {
    let _ = std::fs::remove_file(path);
}

/// How long cancel_convert waits after writing `cancel` before force-killing a sidecar that
/// hasn't terminated on its own. Long enough for a normal cancel to flush and
/// delete the in-progress PST part, short enough to unwedge a stuck engine quickly.
const CANCEL_KILL_CAP: Duration = Duration::from_secs(10);

/// True when the run currently in the slot is the same one whose cancel we're escalating
/// (identified by its spawn instant), so the timed kill can never hit a later run that
/// started after the cancelled one already finished.
fn same_run(current: Option<Instant>, cancelled_at: Instant) -> bool {
    current == Some(cancelled_at)
}

/// On app exit, kill any in-flight sidecar and remove its temp file so closing the window mid-run
/// never orphans the engine process or leaks the temp config/input-list.
fn kill_running_children(app: &AppHandle) {
    if let Some(rc) = app
        .state::<ConvertState>()
        .0
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .take()
    {
        if let Some(child) = rc.child { let _ = child.kill(); }
        remove_temp_file(&rc.temp_path);
    }
    if let Some(rc) = app
        .state::<ScanState>()
        .0
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .take()
    {
        if let Some(child) = rc.child { let _ = child.kill(); }
        remove_temp_file(&rc.temp_path);
    }
}

// The exact CLI argument vector for a conversion run. `expected_total`, when present,
// passes the GUI's already-known message count so the engine skips its convert-time
// boundary count pass; None preserves the count-on-demand behaviour. Some(0) is valid.
fn convert_args(config_path: &str, output_dir: &str, expected_total: Option<i32>) -> Vec<String> {
    let mut args = vec![
        "convert".into(),
        "--config".into(),
        config_path.into(),
        "--output".into(),
        output_dir.into(),
    ];
    if let Some(n) = expected_total {
        args.push("--expected-total".into());
        args.push(n.to_string());
    }
    args
}

/// Why the engine did not start. Antivirus programs sometimes take the file away, and then Windows only says that it is not there.
fn start_error(error: &tauri_plugin_shell::Error) -> String {
    match error {
        // 225 and 226: Windows itself says that the file was blocked or removed as a virus.
        tauri_plugin_shell::Error::Io(e) if e.kind() == std::io::ErrorKind::NotFound || (cfg!(windows) && matches!(e.raw_os_error(), Some(225 | 226))) =>
            "A part of ContinuMail is missing or blocked (mail2pst-cli). An antivirus program may have removed it: look in its history. Install ContinuMail again.".into(),
        e => format!("The conversion program could not start: {e}"),
    }
}

fn exit_error(code: Option<i32>, stderr: &str) -> String {
    match (stderr.trim(), code) {
        ("", Some(code)) => format!("ContinuMail stopped unexpectedly (code {code}). Try again."),
        ("", None) => "ContinuMail stopped unexpectedly. Try again.".into(),
        (text, _) => text.into(),
    }
}

async fn run_sidecar(app: &tauri::AppHandle, args: Vec<String>) -> Result<String, String> {
    let output = app
        .shell()
        .sidecar("mail2pst-cli")
        .map_err(|e| start_error(&e))?
        .args(args)
        .output()
        .await
        .map_err(|e| start_error(&e))?;

    if !output.status.success() {
        return Err(exit_error(output.status.code(), &String::from_utf8_lossy(&output.stderr)));
    }
    Ok(String::from_utf8_lossy(&output.stdout).to_string())
}

#[tauri::command]
async fn check_engine_version(app: tauri::AppHandle) -> Result<String, String> {
    run_sidecar(&app, vec!["--version".to_string()]).await
}

#[tauri::command]
async fn scan_sample(app: tauri::AppHandle) -> Result<String, String> {
    let sample = app
        .path()
        .resolve("resources/sample.mbox", BaseDirectory::Resource)
        .map_err(|e| format!("could not resolve bundled sample: {e}"))?;
    let sample = sample.to_string_lossy().to_string();
    run_sidecar(
        &app,
        vec!["scan".to_string(), "--input".to_string(), sample],
    )
    .await
}

#[tauri::command]
async fn discover_profile(app: tauri::AppHandle, dir: String) -> Result<String, String> {
    run_sidecar(&app, vec!["discover".to_string(), "--input".to_string(), dir]).await
}

#[derive(Serialize)]
struct FileStat {
    path: String,
    size: u64,
}

#[tauri::command]
fn stat_files(paths: Vec<String>) -> Vec<FileStat> {
    paths
        .into_iter()
        .map(|path| {
            let size = std::fs::metadata(&path).map(|m| m.len()).unwrap_or(0);
            FileStat { path, size }
        })
        .collect()
}

#[tauri::command]
async fn start_scan(
    app: AppHandle,
    paths: Vec<String>,
    state: State<'_, ScanState>,
) -> Result<(), String> {
    if paths.is_empty() {
        return Err("No files to scan.".into());
    }
    // Reject a second concurrent scan.
    if state.0.lock().unwrap().is_some() {
        return Err("A scan is already running.".into());
    }

    // Write the input paths to a unique temp file the sidecar will read.
    let list_path = unique_temp_path("scan-inputs", ".txt");
    std::fs::write(&list_path, scan_input_list_content(&paths))
        .map_err(|e| format!("cannot write input list: {e}"))?;
    let list_path_str = list_path.to_string_lossy().to_string();

    // On any failure to launch the sidecar, remove the temp list we just wrote — the
    // async reader task (which owns cleanup on normal exit) never starts in that case.
    let (mut rx, child) = app
        .shell()
        .sidecar("mail2pst-cli")
        .map_err(|e| {
            remove_temp_file(&list_path);
            start_error(&e)
        })?
        .args(scan_args(&list_path_str))
        .spawn()
        .map_err(|e| {
            remove_temp_file(&list_path);
            start_error(&e)
        })?;

    // Store the child BEFORE the reader task starts.
    *state.0.lock().unwrap() = Some(RunningChild {
        child: Some(child),
        temp_path: list_path.clone(),
        started_at: Instant::now(),
    });

    let app_for_task = app.clone();
    tauri::async_runtime::spawn(async move {
        // Buffer stdout and split on newlines — do NOT assume each Stdout event
        // is exactly one JSON line (a record may span events or arrive batched).
        let mut buf = String::new();
        let mut terminated = false;
        while let Some(event) = rx.recv().await {
            match event {
                CommandEvent::Stdout(bytes) => {
                    buf.push_str(&String::from_utf8_lossy(&bytes));
                    for line in drain_lines(&mut buf) {
                        let _ = app_for_task.emit("scan://line", line);
                    }
                }
                CommandEvent::Stderr(bytes) => {
                    let line = String::from_utf8_lossy(&bytes).to_string();
                    let _ = app_for_task.emit("scan://stderr", line);
                }
                CommandEvent::Terminated(payload) => {
                    terminated = true;
                    // Flush any trailing partial line (no terminating newline).
                    let rest = buf.trim_end_matches(|c| c == '\r' || c == '\n').to_string();
                    if !rest.is_empty() {
                        let _ = app_for_task.emit("scan://line", rest);
                    }
                    buf.clear();
                    *app_for_task.state::<ScanState>().0.lock().unwrap() = None;
                    remove_temp_file(&list_path);
                    let _ = app_for_task.emit("scan://exit", payload.code);
                }
                _ => {}
            }
        }
        // Defensive: if the stream ended WITHOUT a Terminated event, no exit was
        // emitted and the frontend Promise would hang forever. Flush any partial
        // line, clear the slot + temp file, and emit a synthetic failure so it rejects.
        if !terminated {
            let rest = buf.trim_end_matches(|c| c == '\r' || c == '\n').to_string();
            if !rest.is_empty() {
                let _ = app_for_task.emit("scan://line", rest);
            }
            *app_for_task.state::<ScanState>().0.lock().unwrap() = None;
            remove_temp_file(&list_path);
            let _ = app_for_task.emit(
                "scan://stderr",
                "Scan process ended without a termination event.".to_string(),
            );
            let _ = app_for_task.emit("scan://exit", -1_i32);
        }
    });

    Ok(())
}

#[tauri::command]
async fn preview_pst(app: AppHandle, input: String) -> Result<String, String> {
    run_sidecar(&app, vec!["export".into(), "--preview".into(), "--input".into(), input]).await
}

fn export_args(input: String, selection: &str, output: &str, include_empty: bool, follow_up: bool, in_notes: bool) -> Vec<String> {
    let mut args = vec!["export".into(), "--input".into(), input, "--selection".into(),
                        selection.into(), "--output".into(), output.into()];
    if !include_empty {
        args.push("--skip-empty".into());
    }
    if !follow_up {
        args.push("--no-follow-up-calendar".into());
    }
    if !in_notes {
        args.push("--no-contact-values-in-notes".into());
    }
    args
}

fn clean_copy_args(input: String, output: &str) -> Vec<String> {
    vec!["clean-copy".into(), "--input".into(), input, "--output".into(), output.into()]
}

#[tauri::command]
async fn start_convert(
    app: AppHandle,
    config: serde_json::Value,
    output_dir: String,
    expected_total: Option<i32>,
    export_input: Option<String>,
    include_empty: Option<bool>,
    follow_up_calendar: Option<bool>,
    contact_values_in_notes: Option<bool>,
    clean_copy_input: Option<String>,
    state: State<'_, ConvertState>,
) -> Result<(), String> {
    // Reserve the slot through spawn so a close request cannot miss a new export.
    let mut slot = state.0.lock().unwrap();
    if slot.is_some() {
        return Err("A conversion is already running.".into());
    }

    app.state::<AcceptState>().set(None);
    // Write the config to a unique temp file the sidecar will read.
    let config_path = unique_temp_path("convert-config", ".json");
    let config_text = serde_json::to_string(&config).map_err(|e| e.to_string())?;
    std::fs::write(&config_path, config_text).map_err(|e| format!("cannot write config: {e}"))?;
    let config_path_str = config_path.to_string_lossy().to_string();

    // On any failure to launch the sidecar, remove the temp config we just wrote — the
    // async reader task (which owns cleanup on normal exit) never starts in that case.
    let (mut rx, child) = app
        .shell()
        .sidecar("mail2pst-cli")
        .map_err(|e| {
            remove_temp_file(&config_path);
            start_error(&e)
        })?
        .args(match (clean_copy_input, export_input) {
            (Some(input), _) => clean_copy_args(input, &output_dir),
            (None, Some(input)) => export_args(input, &config_path_str, &output_dir, include_empty.unwrap_or(true), follow_up_calendar.unwrap_or(true), contact_values_in_notes.unwrap_or(true)),
            (None, None) => convert_args(&config_path_str, &output_dir, expected_total),
        })
        .spawn()
        .map_err(|e| {
            remove_temp_file(&config_path);
            start_error(&e)
        })?;

    // Store the child BEFORE the reader task starts.
    *slot = Some(RunningChild {
        child: Some(child),
        temp_path: config_path.clone(),
        started_at: Instant::now(),
    });
    drop(slot);

    let app_for_task = app.clone();
    tauri::async_runtime::spawn(async move {
        // Buffer stdout and split on newlines — do NOT assume each Stdout event is
        // exactly one JSON line (a record may span events or arrive batched).
        let mut buf = String::new();
        let mut terminated = false;
        let mut acceptable = None;
        let send = |line: String, acceptable: &mut Option<(i32, Vec<String>)>| {
            if let Some(folders) = acceptable_partials(&line) {
                *acceptable = Some(folders);
            }
            let _ = app_for_task.emit("convert://line", line);
        };
        while let Some(event) = rx.recv().await {
            match event {
                CommandEvent::Stdout(bytes) => {
                    buf.push_str(&String::from_utf8_lossy(&bytes));
                    for line in drain_lines(&mut buf) {
                        send(line, &mut acceptable);
                    }
                }
                CommandEvent::Stderr(bytes) => {
                    let line = String::from_utf8_lossy(&bytes).to_string();
                    let _ = app_for_task.emit("convert://stderr", line);
                }
                CommandEvent::Terminated(payload) => {
                    terminated = true;
                    // Flush any trailing partial line (no terminating newline).
                    let rest = buf.trim_end_matches(|c| c == '\r' || c == '\n').to_string();
                    if !rest.is_empty() {
                        send(rest, &mut acceptable);
                    }
                    buf.clear();
                    *app_for_task.state::<ConvertState>().0.lock().unwrap() = None;
                    remove_temp_file(&config_path);
                    app_for_task.state::<AcceptState>().set(acceptable.take().filter(|(code, _)| payload.code == Some(*code)).map(|(_, folders)| folders));
                    let _ = app_for_task.emit("convert://exit", payload.code);
                }
                _ => {}
            }
        }
        // Defensive: if the stream ended WITHOUT a Terminated event, flush any
        // partial line, clear the slot + temp file, and emit a synthetic failure
        // so the frontend can't hang forever.
        if !terminated {
            let rest = buf.trim_end_matches(|c| c == '\r' || c == '\n').to_string();
            if !rest.is_empty() {
                send(rest, &mut acceptable);
            }
            *app_for_task.state::<ConvertState>().0.lock().unwrap() = None;
            remove_temp_file(&config_path);
            let _ = app_for_task.emit("convert://exit", -1_i32);
        }
    });

    Ok(())
}

/// Keeps a partial result, after the user has seen what is missing.
#[tauri::command]
async fn accept_output(app: AppHandle, partial: String) -> Result<Vec<String>, String> {
    if !app.state::<AcceptState>().take(&partial) {
        return Err("This folder is not a result that can be kept.".into());
    }
    let result = match app.shell().sidecar("mail2pst-cli").map(|cli| cli.args(accept_args(&partial))) {
        Ok(cli) => match cli.output().await {
            Ok(out) => accept_result(
                out.status.success(),
                &String::from_utf8_lossy(&out.stdout),
                &String::from_utf8_lossy(&out.stderr),
            ),
            Err(e) => Err(start_error(&e)),
        },
        Err(e) => Err(start_error(&e)),
    };
    if result.is_err() {
        app.state::<AcceptState>().give_back(partial);   // the user can try again
    }
    result
}

#[tauri::command]
fn cancel_convert(app: AppHandle, state: State<'_, ConvertState>) -> Result<(), String> {
    // Graceful cancel first: the engine deletes the in-progress PST part and emits `cancelled`.
    // Best-effort write: if stdin is closed/unresponsive we do NOT bail — the escalation timer
    // below still force-kills this run after the cap, so the slot always recovers.
    let cancelled_at = {
        let mut guard = state.0.lock().unwrap();
        match guard.as_mut() {
            Some(rc) => {
                let child = rc.child.as_mut().ok_or("Waiting for engine termination.")?;
                let _ = child.write(b"cancel\n");
                rc.started_at
            }
            None => return Err("No conversion is running.".into()),
        }
    }; // lock released here — never held across the .await below

    // kill consumes CommandChild. Keep the run and its close guard until
    // the reader observes termination, including when the kill fails.
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(CANCEL_KILL_CAP).await;
        let state = app.state::<ConvertState>();
        let child = {
            let mut guard = state.0.lock().unwrap();
            if !same_run(guard.as_ref().map(|rc| rc.started_at), cancelled_at) {
                return;
            }
            guard.as_mut().and_then(|rc| rc.child.take())
        };
        if let Some(child) = child {
            if child.kill().is_err() {
                let _ = app.emit("convert://kill-failed", ());
            }
        }
    });

    Ok(())
}

#[tauri::command]
fn cancel_scan(state: State<'_, ScanState>) -> Result<(), String> {
    // Scan has no stdin cancel protocol, so recovery is a hard kill: take the child out of the
    // slot, kill it, and remove its temp input-list. Frees a wedged scan so a new one can start.
    match state.0.lock().unwrap().take() {
        Some(rc) => {
            if let Some(child) = rc.child { let _ = child.kill(); }
            remove_temp_file(&rc.temp_path);
            Ok(())
        }
        None => Err("No scan is running.".into()),
    }
}

#[tauri::command]
fn open_folder(app: AppHandle, path: String) -> Result<(), String> {
    app.opener()
        .reveal_item_in_dir(&path)
        .map_err(|e| format!("could not open folder: {e}"))
}

#[tauri::command]
fn open_junk_help(app: AppHandle) -> Result<(), String> {
    app.opener()
        .open_url(
            "https://support.mozilla.org/en-US/kb/thunderbird-and-junk-spam-messages",
            None::<&str>,
        )
        .map_err(|e| format!("could not open link: {e}"))
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    let app = tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_shell::init())
        .manage(ConvertState::default())
        .manage(AcceptState::default())
        .on_window_event(|window, event| {
            if let tauri::WindowEvent::CloseRequested { api, .. } = event {
                let state = window.state::<ConvertState>();
                // Closing would stop the run without asking. The user can cancel it first.
                let running = state.0.lock().unwrap().is_some();
                if running {
                    api.prevent_close();
                    let _ = window.app_handle().emit("convert://close-blocked", ());
                }
            }
        })
        .manage(ScanState::default())
        .invoke_handler(tauri::generate_handler![
            check_engine_version,
            scan_sample,
            discover_profile,
            preview_pst,
            stat_files,
            start_convert,
            start_scan,
            cancel_convert,
            accept_output,
            cancel_scan,
            open_folder,
            open_junk_help,
            profiles::default_thunderbird_profiles_dir,
            profiles::list_thunderbird_profiles,
            profiles::describe_profiles
        ])
        .build(tauri::generate_context!())
        .expect("error while building tauri application");

    app.run(|app_handle, event| {
        if let tauri::RunEvent::ExitRequested { .. } = event {
            kill_running_children(app_handle);
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_engine_that_was_taken_away_is_named_with_the_way_back() {
        let gone = |e: std::io::Error| start_error(&tauri_plugin_shell::Error::Io(e));
        for e in [std::io::Error::from(std::io::ErrorKind::NotFound), std::io::Error::from_raw_os_error(if cfg!(windows) { 225 } else { 2 })] {
            let text = gone(e);
            assert!(text.contains("mail2pst-cli") && text.contains("Install ContinuMail again") && text.contains("antivirus"), "{text}");
        }
        assert!(gone(std::io::Error::other("odd")).contains("odd"));
    }

    #[test]
    fn a_failed_question_shows_only_what_the_engine_says() {
        assert_eq!(exit_error(Some(1), "This file is not a PST.\r\n"), "This file is not a PST.");
        assert_eq!(exit_error(Some(9), " "), "ContinuMail stopped unexpectedly (code 9). Try again.");
        assert_eq!(exit_error(None, ""), "ContinuMail stopped unexpectedly. Try again.");
    }

    #[test]
    fn remove_temp_file_is_idempotent() {
        let p = std::env::temp_dir().join(format!("cm-lifecycle-rm-{}.tmp", std::process::id()));
        std::fs::write(&p, b"x").unwrap();
        assert!(p.exists());
        remove_temp_file(&p);
        assert!(!p.exists());
        remove_temp_file(&p); // second call on a missing file must not panic or error
        assert!(!p.exists());
    }

    #[test]
    fn same_run_matches_only_identical_start_instant() {
        let t = std::time::Instant::now();
        assert!(same_run(Some(t), t)); // same run still in the slot
        assert!(!same_run(None, t)); // slot already cleared (ran to completion)
        let later = t + std::time::Duration::from_secs(1);
        assert!(!same_run(Some(later), t)); // a different (later) run now occupies the slot
    }

    // Scan inputs travel via a temp file (--input-list), NOT as one command-line
    // argument per path: a Thunderbird profile can hold hundreds of mail folders,
    // and repeated --input args blew past the Windows 32,767-char CreateProcess
    // limit ("os error 206", GitHub issue #66).
    #[test]
    fn scan_args_passes_input_list_file_and_progress_flag() {
        assert_eq!(
            scan_args("C:/tmp/inputs.txt"),
            vec!["scan", "--input-list", "C:/tmp/inputs.txt", "--progress", "--keep-going"]
        );
    }

    #[test]
    fn scan_input_list_content_is_one_path_per_line() {
        assert_eq!(
            scan_input_list_content(&["a.mbox".to_string(), "b.mbox".to_string()]),
            "a.mbox\nb.mbox\n"
        );
    }

    #[test]
    fn export_uses_selection_file_and_keeps_spaces() {
        let args = export_args("source file.pst".into(), "selected.json", "out dir", true, true, true);
        assert_eq!(args, ["export", "--input", "source file.pst", "--selection", "selected.json",
                         "--output", "out dir"]);
        assert!(export_args("file.pst".into(), "s", "o", false, true, true).contains(&"--skip-empty".into()));
        assert_eq!(export_args("file.pst".into(), "s", "o", false, false, true).last().unwrap(), "--no-follow-up-calendar");
        assert_eq!(export_args("file.pst".into(), "s", "o", true, true, false).last().unwrap(), "--no-contact-values-in-notes");
    }

    #[test]
    fn clean_copy_keeps_spaces() {
        assert_eq!(clean_copy_args("my mail.pst".into(), "to share.pst"), ["clean-copy", "--input", "my mail.pst", "--output", "to share.pst"]);
    }

    #[test]
    fn convert_args_without_expected_total_omits_flag() {
        assert_eq!(
            convert_args("C:/tmp/cfg.json", "C:/out", None),
            vec!["convert", "--config", "C:/tmp/cfg.json", "--output", "C:/out"]
        );
    }

    #[test]
    fn convert_args_with_expected_total_appends_flag() {
        assert_eq!(
            convert_args("C:/tmp/cfg.json", "C:/out", Some(123)),
            vec!["convert", "--config", "C:/tmp/cfg.json", "--output", "C:/out", "--expected-total", "123"]
        );
    }

    #[test]
    fn convert_args_with_zero_expected_total_still_appends_flag() {
        // 0 is a valid precomputed total (empty-but-valid conversion); only None omits it.
        assert_eq!(
            convert_args("C:/tmp/cfg.json", "C:/out", Some(0)),
            vec!["convert", "--config", "C:/tmp/cfg.json", "--output", "C:/out", "--expected-total", "0"]
        );
    }

    #[test]
    fn drain_lines_splits_batched_records_and_keeps_partial() {
        // Two complete records arrive batched in one chunk, plus a partial third
        // with no terminating newline.
        let mut buf = String::from("{\"type\":\"started\"}\n{\"type\":\"progress\"}\n{\"type\":\"do");
        let lines = drain_lines(&mut buf);
        assert_eq!(lines, vec!["{\"type\":\"started\"}", "{\"type\":\"progress\"}"]);
        // The incomplete record is left in the buffer for the next chunk.
        assert_eq!(buf, "{\"type\":\"do");

        // The rest of the record arrives; now it drains as one complete line.
        buf.push_str("ne\"}\n");
        let lines = drain_lines(&mut buf);
        assert_eq!(lines, vec!["{\"type\":\"done\"}"]);
        assert_eq!(buf, "");
    }

    #[test]
    fn drain_lines_strips_crlf_and_skips_empty_lines() {
        let mut buf = String::from("a\r\n\r\nb\n");
        let lines = drain_lines(&mut buf);
        assert_eq!(lines, vec!["a", "b"]);
        assert_eq!(buf, "");
    }
}

// Exercises the REAL CLI sidecar the GUI spawns, proving the JSON-Lines contract the
// Rust readers depend on: every emitted line is JSON carrying `schemaVersion`; a
// `scan --progress` stream ends with the authoritative single `scan` object; advisory
// `scanProgress` lines clamp `bytes` to `totalBytes`. Locates the published Tauri
// sidecar binary, else falls back to the dotnet build output; SKIPS (no failure) if
// neither is present (a checkout where the engine hasn't been built). Run with
// `cargo test`; CI does so on Windows, after it has built the sidecar.
#[cfg(test)]
mod sidecar_integration_tests {
    use super::{drain_lines, scan_args, scan_input_list_content};
    use std::path::PathBuf;
    use std::process::Command;

    fn manifest() -> PathBuf {
        PathBuf::from(env!("CARGO_MANIFEST_DIR"))
    }

    // (program, leading args) to invoke the CLI, or None if no build is present.
    fn locate_cli() -> Option<(String, Vec<String>)> {
        // 1) Published Tauri sidecar: binaries/mail2pst-cli-<target-triple>[.exe]
        if let Ok(entries) = std::fs::read_dir(manifest().join("binaries")) {
            for e in entries.flatten() {
                let name = e.file_name().to_string_lossy().to_string();
                if name.starts_with("mail2pst-cli") && (name.ends_with(".exe") || !name.contains('.')) {
                    return Some((e.path().to_string_lossy().to_string(), vec![]));
                }
            }
        }
        // 2) Fallback: run the dotnet build output directly.
        for cfg in ["Debug", "Release"] {
            let dll = manifest()
                .join("../../src/Mail2Pst.Cli/bin")
                .join(cfg)
                .join("net10.0/Mail2Pst.Cli.dll");
            if dll.exists() {
                return Some(("dotnet".to_string(), vec![dll.to_string_lossy().to_string()]));
            }
        }
        None
    }

    fn run(program: &str, lead: &[String], args: &[String]) -> (i32, Vec<String>) {
        let out = Command::new(program)
            .args(lead)
            .args(args)
            .output()
            .expect("failed to spawn CLI");
        let mut buf = String::from_utf8_lossy(&out.stdout).to_string();
        if !buf.ends_with('\n') {
            buf.push('\n'); // ensure a final unterminated line still drains
        }
        (out.status.code().unwrap_or(-1), drain_lines(&mut buf))
    }

    #[test]
    fn version_emits_one_versioned_json_line() {
        let Some((prog, lead)) = locate_cli() else {
            eprintln!("skipping: no CLI build found (sidecar binary or dotnet dll)");
            return;
        };
        let (code, lines) = run(&prog, &lead, &["version".to_string()]);
        assert_eq!(code, 0, "version should exit 0");
        assert_eq!(lines.len(), 1, "version prints exactly one line");
        let v: serde_json::Value = serde_json::from_str(&lines[0]).expect("version line is JSON");
        assert_eq!(v["type"], "version");
        assert!(v["schemaVersion"].as_i64().unwrap_or(0) >= 1);
    }

    #[test]
    fn scan_progress_stream_is_jsonlines_and_ends_with_scan() {
        let Some((prog, lead)) = locate_cli() else {
            eprintln!("skipping: no CLI build found (sidecar binary or dotnet dll)");
            return;
        };
        let sample = manifest().join("../../fixtures/sample.mbox");
        if !sample.exists() {
            eprintln!("skipping: fixtures/sample.mbox not found");
            return;
        }

        // Exercise the REAL contract: paths go via a temp --input-list file,
        // exactly as start_scan hands them to the sidecar.
        let list_path = std::env::temp_dir().join(format!(
            "continumail-scan-inputs-test-{}.txt",
            std::process::id()
        ));
        std::fs::write(
            &list_path,
            scan_input_list_content(&[sample.to_string_lossy().to_string()]),
        )
        .expect("write input list");

        let args = scan_args(&list_path.to_string_lossy());
        let (code, lines) = run(&prog, &lead, &args);
        let _ = std::fs::remove_file(&list_path);
        assert_eq!(code, 0, "scan should exit 0");
        assert!(!lines.is_empty(), "scan --progress emits at least the final scan line");

        for line in &lines {
            let v: serde_json::Value =
                serde_json::from_str(line).unwrap_or_else(|_| panic!("not JSON: {line}"));
            assert!(
                v["schemaVersion"].as_i64().unwrap_or(0) >= 1,
                "line missing schemaVersion: {line}"
            );
            if v["type"] == "scanProgress" {
                let b = v["bytes"].as_i64().unwrap_or(0);
                let t = v["totalBytes"].as_i64().unwrap_or(0);
                assert!(b <= t, "scanProgress bytes {b} exceeds total {t}");
            }
        }

        // The LAST line is the authoritative single `scan` object.
        let last: serde_json::Value = serde_json::from_str(lines.last().unwrap()).unwrap();
        assert_eq!(last["type"], "scan", "final line must be the scan result");
        assert!(last["totals"]["messages"].as_i64().unwrap_or(-1) >= 0);
    }
}

#[cfg(test)]
mod result_tests {
    use super::*;

    #[test]
    fn only_a_damaged_source_can_be_accepted() {
        let line = |kind: &str, outcome: &str| format!(r#"{{"type":"{kind}","outcome":"{outcome}","partial":"C:\\a","partials":["C:\\a","C:\\b"]}}"#);
        assert_eq!(acceptable_partials(&line("incomplete", "source-damaged")), Some((3, vec!["C:\\a".to_string(), "C:\\b".to_string()])));
        assert_eq!(acceptable_partials(r#"{"type":"incomplete","command":"export","outcome":"source-damaged","partial":"C:\\a"}"#), Some((3, vec!["C:\\a".to_string()])));
        assert_eq!(acceptable_partials(r#"{"type":"incomplete","command":"export","outcome":"source-damaged","partial":null}"#), None);
        // Of two outputs, only one misses nothing but mail that is not on this computer.
        assert_eq!(acceptable_partials(r#"{"type":"incomplete","outcome":"incomplete","partials":["C:\\a","C:\\b"],"acceptablePartials":["C:\\b"]}"#), Some((4, vec!["C:\\b".to_string()])));
        assert_eq!(acceptable_partials(r#"{"type":"incomplete","outcome":"incomplete","partials":["C:\\a"],"acceptablePartials":[]}"#), None);
        for other in [line("incomplete", "incomplete"), line("done", "source-damaged"), line("cancelled", "source-damaged"), "noise".into()] {
            assert_eq!(acceptable_partials(&other), None);
        }
    }

    #[test]
    fn a_folder_can_be_taken_only_from_the_current_run_and_only_once() {
        let folders = AcceptState::default();
        folders.set(Some(vec!["C:\\a".into(), "C:\\b".into()]));
        assert!(!folders.take("C:\\other"));
        assert!(folders.take("C:\\a"));
        assert!(!folders.take("C:\\a"));
        folders.give_back("C:\\a".into());
        assert!(folders.take("C:\\a"));
        folders.set(None);   // a new run, or an exit code that does not fit
        assert!(!folders.take("C:\\b"));
    }

    #[test]
    fn accept_reads_the_outputs_and_the_reason_for_a_refusal() {
        assert_eq!(accept_args("C:\\a"), vec!["accept", "--partial", "C:\\a"]);
        let accepted = r#"{"type":"accepted","command":"accept","outputs":["C:\\Mail (partial).pst"]}"#;
        assert_eq!(accept_result(true, accepted, ""), Ok(vec!["C:\\Mail (partial).pst".to_string()]));
        assert_eq!(accept_result(false, r#"{"type":"error"}"#, "Already accepted.\n"), Err("Already accepted.".to_string()));
        assert!(accept_result(true, "{}", "").is_err());
        assert!(accept_result(false, "", "").is_err());
    }
}
