# Testing and validation

This page says how ContinuMail is tested, what was run for the current release, and how you can run the tests yourself. What is kept, changed or left out by a conversion is in [Conversion fidelity](CONVERSION-FIDELITY.md). The rules behind the tests are in the [fidelity standard](FIDELITY-STANDARD.md).

The repository has only made-up mail. Private mail is never put in it.

## What was run for 0.4.0

On 27 December 2026, on Windows 11 unless something else is said.

| Test | Result |
| --- | --- |
| .NET tests: units, properties and whole conversions | 8,537 passed, 0 failed, 13 skipped |
| Fidelity corpus in release mode, both directions | 173 messages, 17,006 checks, 0 failed |
| 10 GB there and back, 76,564 made-up mails | Every mail byte for byte, in its folder and order |
| 50 GB there and back, 386,120 made-up mails, one folder of 22.5 GB | Every mail byte for byte, in its folder and order |
| Three real mailboxes: exported, converted to PST and exported again | Every mail byte for byte. The independent reader found no errors |
| Converter ended by force in the middle, 27 tries | No unfinished file looked like a finished one |
| Installer: clean, over 0.3.4, removal | Worked. No file of the user was changed |
| GitHub: Windows x64, Linux x64 and macOS arm64 | All tests passed |

The mailboxes of 10 and 50 GB and the installer steps ran on builds of the same day. The later changes were a branch that only runs on macOS, tests, and the commit number in the program.

Outlook 16 for Windows, Thunderbird 162 and Thunderbird 153 ESR were used to look at converted mail, calendars, contacts and tasks.

**Not done for 0.4.0:**

- The macOS tests passed on GitHub just after the release, on the same program code. Nobody has tried the program by hand on a Mac yet.
- The fuzzers ran for less than two days, not for several days on the final version.
- The PST of 42 GB that came from the 50 GB test was read by the independent reader. It was not opened in Outlook.

## Run the tests

You need the .NET SDK 10.0.4xx, Rust, Node.js and Python 3.12 or later.

```bash
# Engine and command line
dotnet test Mail2Pst.sln

# App: interface
cd desktop && npm ci && npm test

# App: Rust part. It needs the engine and the built interface
npm run sidecar && npm run build && cd src-tauri && cargo test --locked
```

Some tests need a computer clock with summer time. GitHub runs them with the clock of Copenhagen.

### Fidelity corpus

Each case is an original mail with a hand-written description of what must be there after the conversion. An independent PST reader, `tools/pst-validate`, opens the result. It shares no code with the converter.

```bash
dotnet publish src/Mail2Pst.Cli -c Release -o out/cli
cargo build --release --locked --manifest-path tools/pst-validate/Cargo.toml
python tools/fidelity/run.py --cli out/cli/Mail2Pst.Cli --validator tools/pst-validate/target/release/pst-validate --mode release
```

On Windows both programs end in `.exe`. The [readme of the corpus](../tools/fidelity/README.md) has the other checks, for contacts, calendars, tasks and Outlook to Thunderbird. One of them damages good results on purpose, and every damage must be found.

### Fuzzers

- [tools/fuzz](../tools/fuzz/README.md) makes up whole Thunderbird profiles, converts them there and back, and checks every value it put in. It looks for silent loss first.
- [tools/Mail2Pst.Fuzz](../tools/Mail2Pst.Fuzz/README.md) uses SharpFuzz and libFuzzer to search the parsers for crashes, hangs and lost content.
- [tools/Mail2Pst.Soak](../tools/Mail2Pst.Soak) repeats small conversions and damaged files from a seed. One seed: `dotnet run --project tools/Mail2Pst.Soak -c Release -- case 1000000`

Every fault that they find gets a test of its own.

### On GitHub

Each change runs the .NET tests and a packaged command-line program on Windows and Linux, the fidelity corpus, the tests of the app, and the independent PST validation. A change to documents alone skips only the independent PST validation. A separate [check](../.githooks/LEAK_CHECK.md) looks for common signs of private data in every commit.

GitHub often has no Mac free, so a pull request gets its macOS tests on a Mac of our own. The result is the check "Full tests on a Mac (M1)", and main requires it. It is started by hand. The macOS job of GitHub runs once a week and by hand.

## Before a release (by hand)

1. Set the new version in `Mail2Pst.Cli.csproj`, `tauri.conf.json`, `package.json`, `Cargo.toml` and the two lock files of the app, and in the changelog. All checks on GitHub must have passed for that commit.
2. On GitHub, run "Build a release" by hand on `main`, with that commit as the newest. It builds and tries all files and publishes nothing. When it has passed, push the tag. The same steps then make a draft.
3. Download the files from the draft and use them for all steps below. Check them with `SHA256SUMS.txt` and `gh attestation verify`.
4. Scan the installer with an up-to-date Microsoft Defender, and once more on the day after the release.
5. Convert real mailboxes that stay on the computer of the tester. Compare the counts of the source, the report and the mail programs.
6. Open the PST in classic Outlook. Look at folders, texts, pictures, attachments, dates, people, categories, appointments, series, reminders and tasks, and at the photo of a contact.
7. Import an export into a new Thunderbird profile. Look at the same things there.
8. Install the app on a clean Windows, install it over the last release, and remove it.
9. Do the checks below that the release touches.

When something is wrong, delete the draft and the tag, repair it and start again. After publication, never replace a file or move the tag: make a new version.

## Classic Outlook metadata check on Windows

With the .NET SDK 10.0.4xx and a configured classic Outlook profile, run the following from the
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

## Check a PST with ScanPST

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

## Close and cancel in the app (by hand, Windows)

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

## Mutation testing (by hand)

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

## Check your own conversion

1. Keep your original files. The converter only reads them.
2. Read the report. It says "complete", "complete with limitations", "source damaged" or "not complete", and names what is different.
3. Compare the number of messages in each folder.
4. Open the PST in Outlook, or import the export into a new Thunderbird profile. Look at some folders, texts, attachments, contacts and appointments before you rely on the result.
