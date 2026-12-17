# Testing & validation

ContinuMail Converter rewrites mail archives, so correctness matters. This document
describes how the project is tested — both the automated suites you can run, and the
real-world validation method used on actual mail (which, being private, is **not** shipped).

## Automated tests

The engine and the desktop app each have a unit-test suite (~615 engine, ~214 desktop tests
as of v0.2.0, plus a separate engine round-trip integration harness; the suites, not the exact
counts, are the contract):

```bash
# Engine + CLI (xUnit)
dotnet test Mail2Pst.sln

# Desktop frontend (Vitest)
cd desktop && npm test
```

These cover mbox boundary/parse behaviour (including a worked-around MimeKit mbox EOF bug),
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
- **Attachments:** regular files, inline CID images (no phantom paperclip), embedded
  `.eml` messages.
- **Folder structure:** both `mirror` and `flatten` mappings.
- **Metadata:** To/Cc/Bcc recipient types, Reply-To, dates, threading headers, the original Internet headers, and (from a live
  Thunderbird profile) read/unread, replied/forwarded/starred flags, junk, and tags → categories.
- **Splitting:** size-capped output produces complete, non-overlapping parts.
- **End-to-end:** the output PST is opened in Outlook and imported into a test
  Microsoft 365 profile.

## Classic Outlook metadata check on Windows

With .NET 8 and a configured classic Outlook profile, run the following from the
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

For automated, independent (non-Outlook) validation, see the `MAIL2PST_PST_VALIDATOR` gate in
`tests/Mail2Pst.Integration.Tests` and the `tools/pst-validate` crate (a dev/test-only tool, not
shipped in release artifacts).

## Contacts + photos (manual gate — required before any release that includes contacts)

Convert a real Thunderbird profile, open the output PST in Outlook, and confirm a
fully-filled contact shows every field AND its photo on the contact card. `pst-validate`
proves structure and message/contact counts only, not photo rendering, so this manual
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
