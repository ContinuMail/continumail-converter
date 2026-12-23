# ContinuMail Converter

ContinuMail is a free, open-source mail converter for Outlook PST, Thunderbird profiles and mbox archives. It runs locally on Windows, Linux and macOS without uploading mail or requiring Outlook during conversion.

| Migration | Input | Output | Availability |
| --- | --- | --- | --- |
| [Thunderbird to Outlook](#convert-a-thunderbird-profile-on-windows) | Thunderbird profile | Unicode PST with mail and supported contacts, calendars and tasks | v0.3.4 and later |
| [MBOX to PST](#configure-an-archive-conversion) | Local mbox files, including Gmail Takeout | Unicode PST | v0.3.4 and later |
| [Outlook to Thunderbird](#convert-outlook-pst-to-thunderbird-mbox-unreleased) | Unicode PST | Mail folders as mbox files and nested `.sbd` directories | v0.4.0 development builds |

**Release status** — [v0.3.4](https://github.com/ContinuMail/continumail-converter/releases/tag/v0.3.4) is the published version. PST to MBOX export is available on the v0.4.0 development branch in the Windows desktop app and CLI. See the [unreleased changes](CHANGELOG.md).

## How mail metadata moves between Outlook and Thunderbird

When writing a PST, ContinuMail can read Thunderbird’s Mork-based `.msf` folder indexes alongside the mbox files to recover flags, tags and junk status. A standalone mbox may have less metadata.

When exporting a PST, ContinuMail reads Outlook MAPI properties and reconstructs MIME messages. It writes message state and category keywords into Thunderbird-compatible `X-Mozilla-*` headers. Thunderbird builds its own `.msf` indexes when it reads the exported folders. See [conversion fidelity](CONVERSION-FIDELITY.md) for the field mappings and limitations.

## Installation

Download a build from [GitHub Releases](https://github.com/ContinuMail/continumail-converter/releases/latest). The release includes `SHA256SUMS.txt` for verifying downloads. See the [changelog](CHANGELOG.md) for version-specific changes.

| Platform | Download |
| --- | --- |
| Windows 10 or 11, x64 | Desktop installer ending in `_x64-setup.exe` or standalone CLI ending in `-win-x64.exe` |
| Linux, x64 | CLI ending in `-linux-x64`. The system must provide ICU. |
| macOS, Apple Silicon | CLI ending in `-osx-arm64` |

The Windows installer runs per user and includes the CLI. The CLI binaries include the .NET runtime. The installer and binaries are unsigned. On Linux and macOS, grant execute permission with `chmod +x` followed by the downloaded filename.

## Convert a Thunderbird profile on Windows

1. Make sure Thunderbird has downloaded the messages you need. Close Thunderbird and back up the profile, including any mail stored outside it.
2. Select **Thunderbird profile** in the desktop application. Choose the profile directory containing `prefs.js`. For a standalone archive, select the mbox files or their folder tree.
3. Review the accounts and folders found. By default, the desktop application groups mail by account and skips empty folders. Adjust the output groups and folder selection as needed.
4. Check the scan results and available disk space. Choose a new output directory outside the source tree and start conversion.
5. Read `conversion-report.txt` and verify the PST files before removing or changing any source data.

### If mail is missing from the scan

| What you see | What to check |
| --- | --- |
| An empty parent with populated subfolders | A folder's own count excludes its children. Expand the folder and check each child. Thunderbird stores subfolders in a sibling directory such as `Inbox.sbd`. |
| `Inbox.msf` exists but `Inbox` is missing or empty | The `.msf` file is an index. Conversion requires the local message data. Check offline synchronization in Thunderbird. |
| An account is absent | Check **Local Directory** in Thunderbird's account settings. If mail is stored outside the profile, select that directory separately with **Select folder tree**. |
| A folder contains individual message files under `cur` | This may be Maildir. The converter reads mbox storage only. Export the folder to mbox first. |

## Command-line usage

The examples assume the downloaded executable is available on your `PATH` as `mail2pst-cli` (`mail2pst-cli.exe` on Windows). Replace the example paths with your own.

```sh
mail2pst-cli version
mail2pst-cli discover --input "profiles/example.default"
mail2pst-cli scan --input "archives/Inbox.mbox" --input "archives/Sent.mbox"
mail2pst-cli convert --profile "profiles/example.default" --output "out/profile"
```

- `discover` lists sources, folder mappings and discovery warnings as JSON. It does not count messages.
- `scan` parses mbox files without creating a PST. The JSON result includes message counts, date ranges, raw file sizes (`sourceBytes`) and estimated output sizes (`bytes`). For long lists, use `--input-list paths.txt` with one path per line.
- `convert --profile` discovers the profile and uses one output group by default. Use `--config` to specify conversion options.

### Conversion and export results

For `convert` and non-preview `export`, check the process exit code and the last JSON line.

| Exit | Event | Meaning |
| --- | --- | --- |
| 0 | `done` | `complete` or `complete-with-limitations` |
| 1 | `error` | Fatal failure. `outputs` lists files that were already finished and verified. Do not use files listed in `unverifiedOutputs`. |
| 2 | `cancelled` | The run was interrupted. |
| 3 | `incomplete` | `source-damaged` means the source itself is damaged. The output waits in `partial` until you accept it. |
| 4 | `incomplete` | `incomplete` means the converter omitted, changed or could not verify data. The output is withheld in `partial`. |

Both `done` and `incomplete` include `outcome`, `outputs`, the report path in `report`, and an `issues` array grouped by `code` and `origin` with a `count` for each pair. Converter issues take precedence over source damage. `skipped` counts messages. Mailboxes, address books and calendars that could not be read are counted in `sourcesSkipped`, and PST folders in `foldersUnreadable`, because how much they held is unknown. In the report, `sources` names the folder behind each `source #N`. Profile discovery omissions can cause exit 4 even when every discovered message converted. Keep the originals and review the report before using partial output.

Files are written in a folder named `<Name>.partial-<id>` beside the destination. They get their final names only when the output is complete, and nothing is ever replaced. With several outputs, each one is judged on its own. `partials` lists the folders of outputs that were not published, and `leftovers` lists folders from earlier runs. A folder whose `state.json` says `Running` comes from a run that was stopped. Delete such folders yourself when you no longer need them. They contain mail.

To use an output after exit 3, read the report first and then accept what is missing:

```powershell
mail2pst-cli accept --partial "out/Archive.partial-<id>"
```

The files are published as `Archive (partial)`, and the report keeps its list of missing items. Withheld outputs from exit 4 cannot be accepted.

### Configure an archive conversion

Save the following as `config.json`. Relative source paths resolve from the working directory where you run the CLI.

```json
{
  "outputs": [
    {
      "name": "Personal",
      "folderMapping": "mirror",
      "includeEmptyFolders": true,
      "sources": [
        { "path": "archives/Inbox.mbox", "type": "mbox" },
        { "path": "archives/2024.mbox", "type": "mbox", "targetFolderPath": ["Archive", "2024"] }
      ]
    }
  ]
}
```

```sh
mail2pst-cli convert --config config.json --output "out/personal"
```

Each output group produces one PST by default. This example writes `Personal.pst`. The CLI keeps empty folders by default. Use `flatten` instead of `mirror` to combine sources into one folder. An explicit `targetFolderPath` overrides the mapping for that source. Use `targetFolder` for a single folder name or `targetFolderPath` for a nested path.

To split a group, set `maxSizeMB` on that group. Parts use names such as `Personal-1.pst` and `Personal-2.pst`. The size is an estimate. A part can exceed the target because the writer checks file size periodically and keeps each item together.

### Convert Outlook PST to Thunderbird MBOX (unreleased)

The development build can export mail folders from a Unicode PST. This feature is unavailable in v0.3.4. Close Outlook and work from a copy of the PST.

In the Windows app, select **Outlook PST → Thunderbird / mbox** and choose the PST. Each checkbox selects the messages directly in that folder. Select child folders separately. Choose a destination outside any active Thunderbird profile. The app creates a subfolder named after the source file, such as `Personal-mbox`. Select **Show report** after export to locate the text report.

From the CLI, use a fresh output directory. The first command previews folder IDs, paths and message counts. The second exports all mail folders.

```sh
mail2pst-cli export --preview --input "archives/Personal.pst"
mail2pst-cli export --input "archives/Personal.pst" --output "out/thunderbird"
```

For a subset, add `--selection selection.json` to the export command. The file must contain the preview's `stamp` string and a nonempty `ids` array of numeric folder IDs. Preview again if the PST changes. Use **Cancel export**, Ctrl+C or a line containing `cancel` on standard input to stop before the output directory is published.

The exporter writes one mbox file per populated mail folder and uses `.sbd` directories for subfolders. Add `--include-empty` to keep empty mail folders. The example writes `out/thunderbird.export-report.json` and `out/thunderbird.export-report.txt` alongside the output directory. If those names are taken, the reports get the next free number. A report error leaves the exported mail in place.

This operation reconstructs MIME messages from PST properties. It exports mail only. Check the reports for skipped messages, missing or damaged attachments and attached Outlook items. An attached contact, appointment or task keeps only its title, text and attachments. For Exchange addresses the exporter checks stored SMTP properties. If From, To or CC has no usable mailbox, it checks the corresponding transport header. A role that is empty in the PST while other recipients are present stays empty. It does not guess addresses from names, merge a partial list with a header or restore BCC from transport headers. Other stored internet headers are exported unchanged and in their original order. If a stored header disagrees with the PST, the PST wins. Follow-up flags are not exported yet, and each one is reported. Check warnings for unresolved recipients and verify reply addresses before using exported mail. Messages with only a compressed RTF body are converted to HTML and plain text, and formatting may differ.

### Automation and reports

`convert` writes one JSON event per line to standard output. Send `cancel` on standard input or press Ctrl+C to request cancellation. After an interrupted run, completed parts are in the folder named in `partial`. The [exit codes](#conversion-and-export-results) are the same for `convert` and `export`.

The output directory contains `conversion-report.txt` and `conversion-report.json`. Earlier reports are kept, and later ones are numbered. Reports and diagnostic output can include local paths, folder names and message details. Redact sensitive information before sharing them. See [security and privacy](SECURITY.md).

## Verification and limitations

Open the destination in classic Outlook or in a separate Thunderbird test profile with mbox storage. Compare folder counts with the source and check representative messages, including dates, HTML bodies, inline images and attachment contents. Keep the original archive until you have verified the result.

- **Counts.** An mbox can contain obsolete copies of messages. Profile conversion can use the Thunderbird index to exclude them. Raw scan counts can therefore differ from the number written. Check the report for skipped items.
- **Message state.** Profile conversion uses `.msf` indexes for flags, tags and junk status. Standalone mbox files may retain some flags in `X-Mozilla-Status` headers. Thunderbird tags map to Outlook categories and stars map to a plain follow-up flag, which does not appear in the To-Do list. The same flag becomes a star on the way back. When a PST is exported, a `Star` category currently comes back as a tag named `Star`, not as a star.
- **Category colours.** Classic Outlook uses the primary store's category list. A secondary PST may show names without colours. See [viewing category colours](VIEWING-CATEGORY-COLOURS.md) and [how colours are stored](HOW-CATEGORY-COLOURS-WORK.md).
- **Message content.** Malformed MIME can result in missing attachments or skipped messages. Plain text generated from HTML is approximate.
- **Large folders.** In tests with 65,536 messages in one folder, ScanPST reported an index count error for both converter output and an Outlook-created control. An independent reader verified all rows in both files. See [test methods and results](TESTING.md).

### PST export verification and limitations

In a local check, two overlapping archives exported 319 and 317 messages with no reported skips. All 16 attachment and inline payloads in each archive matched the source bytes. In 15 messages checked per archive in offline Thunderbird, all 14 embedded image references loaded. Remote images stayed blocked. Separate synthetic messages verified BCC and distinct sent and received times when a Received header was present.

Some Unicode PST subjects contain control characters where Windows-1252 punctuation was intended. The exporter interprets U+0092 between letters as an apostrophe and U+0096 or U+0097 between spaces or alphanumeric characters as an en dash or em dash. This is a heuristic. Each corrected subject produces a warning. In a follow-up check, Thunderbird displayed all 16 corrected subjects as they appeared in the second archive.

A separate offline test used a temporary PST populated with sender and recipient properties from 141 Outlook messages and synthetic bodies. Thunderbird 140.17.0 matched all 141 senders and 152 recipients by name, address and role, including 146 Exchange recipients with stored SMTP addresses. The sample had no BCC recipients. Synthetic cases covered BCC and incomplete recipient rows. A native Exchange PST export still needs independent verification.

One source Message-ID contained unquoted semicolons. Export preserved it in full, although Python's email parser read only the prefix. In an offline mbox to PST to mbox test, Thunderbird 140.17.0 kept all 12 synthetic IDs intact and grouped all nine replies under the expected parents in three conversations. The test included two 325-character IDs with the same prefix and replies with only In-Reply-To. Other clients may interpret malformed IDs differently.

The exporter preserves Received and Delivery-Date headers. If neither supplies a usable timestamp and the PST delivery time differs from the submit time, the exporter writes Delivery-Date without adding a Received hop. If the submit time is missing, the stored Date header is used. If there is none, the message gets no Date header, because the delivery time is not the time it was sent. In a four-message synthetic test, Thunderbird 140.17.0 showed the expected Date and Received columns in all four cases, including a message delivered 20 minutes after submission across midnight UTC.

Once the fixes are in place, run an extended [fuzz and reliability campaign](TESTING.md#extended-fuzz-and-reliability-testing) across both conversion directions and the desktop workflow. The checks above cover a limited sample.

## Build and test

From the repository root, use the .NET 10 SDK to build the engine and CLI and convert the included two-message sample. Use a fresh output path for each run.

```sh
dotnet build Mail2Pst.sln
dotnet test Mail2Pst.sln
dotnet run --project src/Mail2Pst.Cli -- scan --input fixtures/sample.mbox
dotnet run --project src/Mail2Pst.Cli -- convert --config fixtures/sample-config.json --output out/sample
```

The Windows desktop build also requires Node.js LTS, npm, Rust with the x64 MSVC toolchain, Visual Studio C++ Build Tools and WebView2. The Tauri commands build the bundled CLI automatically.

```sh
cd desktop
npm ci
npm test
npm run tauri dev
```

Run `npm run tauri build` from `desktop` to create the Windows installer. See [contributing](CONTRIBUTING.md) for the development workflow and contributor agreement.

## License and dependencies

ContinuMail Converter is licensed under [GPL-3.0-or-later](LICENSE). See [NOTICE](NOTICE) for attribution and [TRADEMARKS.md](TRADEMARKS.md) for terms covering the name and brand assets.

- [PSTFileFormat](https://github.com/ROM-Knowledgeware/PSTFileFormat) by Tal Aloni provides the PST writer. The [vendored source](vendor/PSTFileFormat/) includes [local modifications](vendor/PSTFileFormat-MODIFICATIONS.md) and remains under LGPLv3.
- [MimeKit](https://github.com/jstedfast/MimeKit) by Jeffrey Stedfast parses MIME messages under the MIT license.
- [MorkReader](https://github.com/knk106/MorkReader) served as a reference for the project's independent Thunderbird `.msf` parser.
