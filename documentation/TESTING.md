# Testing & validation

ContinuMail Converter rewrites mail archives, so correctness matters. This document
describes how the project is tested — both the automated suites you can run, and the
real-world validation method used on actual mail (which, being private, is **not** shipped).

## Gmail IMAP sample in Outlook

A local test read 189 fully downloaded Inbox messages from Outlook and built a temporary Unicode PST from their properties, decoded bodies and attachments. The fixture used UTF-8 for HTML. This checks the PST export path using Outlook data. A PST created by Outlook itself can have a different structure.

The export completed without warnings or skips. After reversing mbox escaping and normalizing line endings and final newlines, both plain text and HTML matched for all 189 messages. All 38 attachment payloads matched byte for byte. Offline Thunderbird 140.17.0 indexed all messages with matching Message-IDs, read states, sent and received times, 189 sender addresses and 191 recipient addresses. Five exported subjects and one display name differed in whitespace. In total, 15 indexed subjects differed from Outlook in spacing or emoji variation selectors.

Only the Inbox had synced mail during this test. In a separate synthetic check, the same Message-ID appeared in Inbox, All Mail and Project. Thunderbird retained each copy and its own read state. The regression test `SameMessageIdInMultipleFolders_KeepsEachCopyAndItsReadState` also checks mbox escaping of lines beginning with `From ` and `>From `. A later read-only Outlook IMAP snapshot contained 20,852 mail entries in 18 populated folders. Of 19,334 distinct Message-IDs, 1,477 appeared in multiple folders. An offline replay replaced folder names and IDs with anonymous identifiers and used synthetic content. All 3,108 sampled folder, ID and read-state combinations matched in Thunderbird after mbox to PST to mbox conversion. This tests folder copies and flags. It does not establish Gmail label or category equivalence. Keep private mail and generated archives out of source control.

## Extended fuzz and reliability testing

The development tool in [tools/Mail2Pst.Soak](../tools/Mail2Pst.Soak) runs deterministic synthetic cases. Each seed mutates 32 Mork and 32 mbox inputs using the existing [parser targets](../tools/Mail2Pst.Fuzz/README.md), then exercises a separate valid mbox → PST → mbox conversion. It checks folder counts, paths, recipients, IDs, dates, read state, body text and attachment bytes. Parser mutations check for unexpected exceptions. Round trips check data fidelity. The tool uses no user profiles or network services.

Replay a single seed from the repository root with the .NET 10 SDK.

```sh
dotnet run --project tools/Mail2Pst.Soak -c Release -- case 1000000
```

For unattended use, publish a self-contained executable for the target OS. From a dedicated directory outside the repository, run the published executable with `run <first-seed> <UTC-deadline>`. Use an ISO 8601 timestamp with a Z suffix within four days. Use a new seed range and directory for each build. Each batch starts a fresh worker. The supervisor waits 30 seconds between batches, checks disk space and stops after repeated failures, 10,000 cases or the deadline. Create an empty `STOP` file inside `soak-<first-seed>` to request an early stop.

The run directory holds `starts.jsonl` with each seed recorded before launching its worker, `events.jsonl` with results, errors, total time and worker phase start offsets in milliseconds, `status.json` with the latest counts and `finished.json` with the stop reason. Restarting with the same arguments resumes an unfinished run. The run directory belongs to one build and deadline. A run that finished no case, or that a disk problem stopped, is not a success. After each worker exits, the supervisor removes its private scratch directory and reports cleanup failures. Check for interrupted records, time gaps, timeouts and early stops before reporting results. Replay findings with the same build and OS. Keep private data out of logs, seeds and regression fixtures.

### Before v0.4.0 release

After the fidelity fixes, freeze the candidate and run a multi-day campaign. Record the revision, OS, runtime, seeds, elapsed time, memory and disk use. Include the following work beyond the synthetic tool.

- Run coverage-guided Mork and mbox fuzzing with SharpFuzz. Exercise MIME encodings, legacy subjects, malformed thread headers, nested parts, inline images and attachments.
- Vary profile discovery, folder layouts, selection, splitting and item types including contacts, calendars and tasks. Exercise PSTs created by Outlook as well as converter output.
- Stress both CLI directions, desktop progress and reporting, repeated cancellation, forced shutdown, interrupted writes, locked files and disk exhaustion in isolated test volumes. Verify source hashes, existing destinations and cleanup.
- Reopen outputs with independent readers and inspect representative mail in Thunderbird and Outlook. Check delivery times, threading and payload hashes. Cover Windows x64, macOS arm64 and Linux x64 where supported.
- Minimize failures, add synthetic regression tests and repeat affected cases on the fixed build. Investigate every unexplained crash, hang, count discrepancy or content change before release.

## Automated tests

The engine has unit, property and round-trip integration tests. The desktop application has separate frontend and Rust tests.

```bash
# Engine + CLI (xUnit)
dotnet test Mail2Pst.sln

# Desktop frontend (Vitest)
cd desktop && npm test
```

These cover mbox boundary/parse behaviour (including text lines that start with "From ", which the mbox reader of MimeKit takes for a new mail),
PST writing and metadata fidelity, size-based splitting, output-name validation, the
CLI JSON-Lines contract — plus the v0.2.0 surface:
Thunderbird `.msf`/Mork parsing and flag/junk/tag enrichment, tag → Outlook-category mapping
and colour-plan building, profile discovery and multi-account routing, and junk/expunged
handling.

The repository contains only **synthetic fixtures** (`fixtures/`) — no real mail.

## Real-corpus validation (methodology, no corpus shipped)

Releases are validated against **real** archives — Google Takeout exports and
Thunderbird/Exchange `.mbox` files — held locally and **never committed** (`testdata/` is
gitignored; it contains private mail). For each corpus the following is checked:

- **Counts:** messages reported by `scan` vs reported by `convert` vs visible in Outlook.
- **Bodies:** HTML rendering and the plain-text fallback.
- **Attachments:** regular files, inline CID images (Outlook shows a paperclip for them too), embedded
  `.eml` messages.
- **Folder structure:** both `mirror` and `flatten` mappings.
- **Metadata:** To/Cc/Bcc recipient types, Reply-To, dates, threading headers, the original Internet headers, and (from a live
  Thunderbird profile) read/unread, replied/forwarded/starred flags, junk, and tags → categories.
- **Splitting:** size-capped output produces complete, non-overlapping parts.
- **End-to-end:** the output PST is opened in Outlook and imported into a test
  Microsoft 365 profile.

## Classic Outlook metadata check on Windows

With .NET 10 and a configured classic Outlook profile, run the following from the
repository root. Supply the CLI extracted from the Windows installer.

```powershell
dotnet run --project tools/outlook-smoke -c Release -- "C:\path\to\mail2pst-cli.exe"
```

The tool converts two synthetic messages into a single temporary PST, attaches it
to the active Outlook profile and checks the nested folder names, Unicode text,
read flags, recipients, two Reply-To addresses, delivery trail, date fallback and
transport headers. It reads only the test folder and sends no mail. It detaches
the store and waits up to six minutes for Outlook to release the temporary files.
A nonzero exit indicates a failed check or cleanup problem.

## Manual PST validation (release checklist only)

Use the Outlook Inbox Repair Tool (`scanpst.exe`) for the manual release check.
Recent Office versions also support [command-line scans](https://learn.microsoft.com/en-us/microsoft-365-apps/outlook/data-files/scanpst-exe-runs-multiple-passes).
For an automated smoke test, run `scanpst.exe -silent -no repair -log replace -file "sample.pst"`
on a disposable copy. A quiet log alone does not establish the repair recommendation.

1. Create an empty Unicode PST in classic Outlook as a control. Detach it and exit
   Outlook before copying it. Record the Outlook and ScanPST versions.
2. Generate representative single and split outputs. Reserve pristine copies before
   opening any in Outlook, which can modify the file. Check folder counts, message
   identities, bodies and attachments on separate copies in Outlook.
3. Run interactive ScanPST on disposable copies of the control and each pristine
   output. Record the exact verdict and log diagnostics. Cancel without repairing.
4. Distinguish a clean scan from an optional repair notice. ScanPST 16.0.20625.20232
   reported minor inconsistencies even for a new 265 KiB Outlook PST with zero items.
   An optional notice matching the control is inconclusive. Require independent
   readback and Outlook checks, and investigate any additional diagnostics.
5. Treat recommended repairs, missing messages and failed index checks as release
   blockers pending investigation. Never repair the only copy of an archive.
6. Detach test stores and remove disposable archives, including after a failed check.
   Keep the results and logs free of personal mail data.

### Reproducing the large-folder diagnostic

Use generated messages with unique subjects. Keep splitting disabled and create one
folder per test, with 65,535, 65,536 and 65,537 messages respectively. At 65,536,
also create a new Unicode PST in classic Outlook and use Outlook to copy the test
folder into it. This gives Outlook responsibility for writing the destination table.
Detach both stores before scanning. Compare the two logs and final dialogs, and
check actual message identities in Outlook and row lookups with the independent reader.

On Windows with ScanPST 16.0.20625.20232, both the untouched converter output
and the Outlook destination produced `cRow=65536, cRowBTH=0`. Both final dialogs
reported errors and counted 65,536 items. Both logs proposed adding every message
back to the database. No repair was run. The converter runs
at 65,537 and 100,000 reported index counts of 1 and 34,464. This pattern is
consistent with a 16-bit counter wrapping in the scanner. It does not explain
unrelated diagnostics or establish that repair is safe. Record any differences
from the Outlook control separately.

For automated, independent (non-Outlook) validation, see the `MAIL2PST_PST_VALIDATOR` (or `MAIL2PST_VALIDATOR`) gate in
`tests/Mail2Pst.Integration.Tests` and the `tools/pst-validate` crate (a dev/test-only tool, not
shipped in release artifacts).

## Contacts + photos (manual gate — required before any release that includes contacts)

Convert a real Thunderbird profile, open the output PST in Outlook, and confirm a
fully-filled contact shows every field AND its photo on the contact card. `pst-validate`
reads the stored values and counts, but cannot show how a photo looks, so this manual
check is required before a release that includes contacts.

## Mutation testing (Stryker.NET) — manual quality gate

The calendar/tasks code has a scoped [Stryker.NET](https://stryker-mutator.io/docs/stryker-net/)
config so you can check how well the tests actually *catch* changes (not just that they pass).
It is a **manual** gate — a full run takes ~15–20 min (it instruments the whole `Mail2Pst.Core`
project once to capture coverage), so it is **not** wired into CI.

```bash
dotnet tool install -g dotnet-stryker      # one-time
cd tests/Mail2Pst.Core.Tests
dotnet-stryker                             # uses the committed stryker-config.json
# HTML report -> tests/Mail2Pst.Core.Tests/StrykerOutput/<timestamp>/reports/mutation-report.html
```

`stryker-config.json` scopes mutation to the calendar/task source (the vendored
`PSTFileFormat` byte-writers are byte-gated separately and excluded). `StrykerOutput/` is
gitignored. Mutation score is a **diagnostic, not a pass/fail metric** (`break` threshold is
`0`): warning-string and defensive-branch mutants survive by design and aren't worth chasing —
use the surviving-mutant list to find genuinely under-tested *logic*.

## Validating your own conversion

You can build the same confidence with your own mail:

1. Keep your original `.mbox` (the tool only ever reads it).
2. Run `scan`, then `convert`.
3. Compare the message counts and review `conversion-report.txt` for skips/warnings.
4. Open the resulting `.pst` in Outlook (or import into a test profile) and spot-check
   folders, bodies, and attachments before relying on the output.

## Desktop sidecar lifecycle (manual, Windows)

These cover the GUI↔sidecar lifecycle that unit tests can't reach.

1. **Close-during-convert:** start a conversion of a large profile; while it's running, close the
   app window. Verify in Task Manager that no `mail2pst-cli*` process remains, and that no
   `continumail-convert-config-*` file is left in `%TEMP%`.
2. **Close-during-scan:** start a scan of a large profile; close the window mid-scan. Verify no
   `mail2pst-cli*` process remains and no `continumail-scan-inputs-*` file is left in `%TEMP%`.
3. **Cancel escalation:** start a conversion and cancel it. A normal cancel completes promptly; a
   sidecar that ignores the cancel is force-killed within ~10s and the app can start a new
   conversion afterward (slot freed).
4. **Scan recovery:** if a scan wedges, calling the `cancelScan()` API (the new recovery wrapper in
   `engine.ts` — e.g. from the app's dev console during testing, or once wired to a control) frees
   the slot so a new scan can start.
5. **Regression:** a normal conversion and a normal scan still complete and report their result.
   Verify no temp file **from the current run** remains in `%TEMP%` — check the exact prefixes
   `continumail-convert-config-` and `continumail-scan-inputs-` (ignore stale files from older
   builds; match on the current run's PID/timestamp if in doubt).

## Earlier checks of the PST export

In a local check, two overlapping archives exported 319 and 317 messages with no reported skips. All 16 attachment and inline payloads in each archive matched the source bytes. In 15 messages checked per archive in offline Thunderbird, all 14 embedded image references loaded. Remote images stayed blocked. Separate synthetic messages verified BCC and distinct sent and received times when a Received header was present.

Some Unicode PST subjects contain control characters where Windows-1252 punctuation was intended. The exporter interprets U+0092 between letters as an apostrophe and U+0096 or U+0097 between spaces or alphanumeric characters as an en dash or em dash. This is a heuristic. Each corrected subject produces a warning. In a follow-up check, Thunderbird displayed all 16 corrected subjects as they appeared in the second archive.

A separate offline test used a temporary PST populated with sender and recipient properties from 141 Outlook messages and synthetic bodies. Thunderbird 140.17.0 matched all 141 senders and 152 recipients by name, address and role, including 146 Exchange recipients with stored SMTP addresses. The sample had no BCC recipients. Synthetic cases covered BCC and incomplete recipient rows. A native Exchange PST export still needs independent verification.

One source Message-ID contained unquoted semicolons. Export preserved it in full, although Python's email parser read only the prefix. In an offline mbox to PST to mbox test, Thunderbird 140.17.0 kept all 12 synthetic IDs intact and grouped all nine replies under the expected parents in three conversations. The test included two 325-character IDs with the same prefix and replies with only In-Reply-To. Other clients may interpret malformed IDs differently.

The exporter preserves Received and Delivery-Date headers. If neither supplies a usable timestamp and the PST delivery time differs from the submit time, the exporter writes Delivery-Date without adding a Received hop. If the submit time is missing, the stored Date header is used. If there is none, the message gets no Date header, because the delivery time is not the time it was sent. In a four-message synthetic test, Thunderbird 140.17.0 showed the expected Date and Received columns in all four cases, including a message delivered 20 minutes after submission across midnight UTC.
