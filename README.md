# ContinuMail Converter

**A free, open-source converter for email, calendars, contacts and tasks between Outlook and Thunderbird.** It converts Outlook PST files, Thunderbird profiles and mbox archives on your own computer. Nothing is uploaded, and Outlook is not needed for the conversion.

[Download](https://github.com/ContinuMail/continumail-converter/releases/latest) · [Website](https://www.continumail.com/) · [Command line](documentation/COMMAND-LINE.md) · [What is kept](documentation/CONVERSION-FIDELITY.md) · [Changes](CHANGELOG.md)

![The options page of ContinuMail Converter: calendar events, tasks and contacts are selected beside the mail folders of a Thunderbird account](media/app-options.png)

*The Windows app, with made-up accounts.*

## Supported formats

| From | To | What is converted |
| --- | --- | --- |
| Thunderbird profile, with mbox or Maildir folders | Outlook PST | Mail, calendars, contacts, tasks |
| Mbox files, including Gmail Takeout | Outlook PST | Mail |
| Outlook PST | Thunderbird profile to import, with mbox mail folders, address books and iCalendar (`.ics`) files | Mail, calendars, contacts, tasks |

The PST must be a Unicode PST, the format of Outlook 2003 and later. Outlook to Thunderbird needs v0.4.0 or later. Notes and journal entries of Outlook have no place in Thunderbird. They are counted and reported, not converted.

## What you can expect

- **Your folders, and how your mail is marked.** Folder structure, read and replied marks, stars and tags come along. Tags become Outlook categories, with the nearest colour that Outlook has.
- **Every result is checked.** The converter opens each finished file again and compares it with the source.
- **It says what is missing.** The report lists what was changed or left out. An incomplete result is held back and never called complete.
- **A way back.** Mail that nobody changed in Outlook comes back from the PST byte for byte. This is on by default and [can be turned off](documentation/COMMAND-LINE.md#what-the-pst-keeps-and-a-copy-to-give-away).

[Conversion fidelity](documentation/CONVERSION-FIDELITY.md) has the full list of what is kept, changed and left out. The [fidelity standard](documentation/FIDELITY-STANDARD.md) has the rules behind it.

## Installation

Download a build from [GitHub Releases](https://github.com/ContinuMail/continumail-converter/releases/latest). The release includes `SHA256SUMS.txt` for verifying downloads. See the [changelog](CHANGELOG.md) for version-specific changes.

| Platform | Download |
| --- | --- |
| Windows 10 or 11, x64 | Desktop installer ending in `_x64-setup.exe` or standalone CLI ending in `-win-x64.exe` |
| Linux, x64 | CLI ending in `-linux-x64`. The system must provide ICU. |
| macOS, Apple Silicon | CLI ending in `-osx-arm64` |

The Windows installer runs per user and includes the CLI. The CLI binaries include the .NET runtime. The installer and binaries are unsigned. On Linux and macOS, grant execute permission with `chmod +x` followed by the downloaded filename.

## Thunderbird to Outlook

1. Make sure Thunderbird has downloaded the messages you need. Close Thunderbird and back up the profile, including any mail stored outside it.
2. Select **Thunderbird profile** in the desktop application. Choose the profile directory containing `prefs.js`. For a standalone archive, select the mbox files or their folder tree.
3. Review the accounts and folders found. By default, the desktop application groups mail by account and keeps empty folders. Adjust the output groups and folder selection as needed.
4. Check the scan results and available disk space. Choose a new output directory outside the source tree and start conversion.
5. Read `conversion-report.txt` and verify the PST files before removing or changing any source data.

### If mail is missing from the scan

| What you see | What to check |
| --- | --- |
| An empty parent with populated subfolders | A folder's own count excludes its children. Expand the folder and check each child. Thunderbird stores subfolders in a sibling directory such as `Inbox.sbd`. |
| `Inbox.msf` exists but `Inbox` is missing or empty | The `.msf` file is an index. Conversion requires the local message data. Check offline synchronization in Thunderbird. |
| An account is absent or shows no mail | Check that the right profile is selected: the list shows how much mail each one has and when it was last used. Mail that Thunderbird keeps outside the profile is read by itself. If its drive or network share is not connected, connect it and scan again. |
| A folder contains individual message files under `cur` | This is Maildir. The converter reads it like any other mail folder of a profile, also when a profile has both kinds. |

## Outlook to Thunderbird

![The Outlook to Thunderbird page: a PST is chosen, with its folders and message counts](media/app-outlook-to-thunderbird.png)

1. Close Outlook and make a copy of the PST.
2. Select **Outlook PST → Thunderbird / mbox** and choose the copy.
3. Select the folders. Each checkbox covers only what is in that folder itself.
4. Choose a destination outside your Thunderbird profile and start the export. Read the report.
5. In Thunderbird, choose **Tools > Import**, **Import from a Thunderbird profile** and **Choose a profile folder**, and select the output folder. Your own accounts and mail are not changed.

Calendars need one more step. See [contacts, calendars and tasks](documentation/COMMAND-LINE.md#exported-contacts-and-calendars), also for how to undo an import.

## Command line

```sh
mail2pst-cli convert --profile "profiles/example.default" --output "out/profile"
mail2pst-cli export --input "archives/Personal.pst" --output "out/thunderbird"
```

The first command makes a PST of a Thunderbird profile. The second makes a Thunderbird profile of a PST. [Command line](documentation/COMMAND-LINE.md) describes all commands, options, exit codes and reports.

## Check the result

Open the destination in classic Outlook or in a separate Thunderbird test profile. Compare folder counts with the source and check representative messages, including dates, HTML bodies, inline images and attachment contents. Keep the original archive until you have verified the result.

- **Counts.** An mbox can contain obsolete copies of messages. Profile conversion can use the Thunderbird index to exclude them. Raw scan counts can therefore differ from the number written. Check the report for skipped items.
- **One file per message (Maildir).** Keep the `.msf` index beside the folder. Thunderbird writes flags and tags only there, and never into the message files. Without the index the result says so (`folder-index-missing`). Files in `new` and files that the index does not list are converted, although Thunderbird does not show them (`unindexed-mail-kept`). Files that are not where a message belongs, such as unfinished ones in `tmp`, are not converted. They are counted (`maildir-file-not-read`), and the run is then incomplete.
- **Message state.** Profile conversion uses `.msf` indexes for flags, tags and junk status. Standalone mbox files may retain some flags in `X-Mozilla-Status` headers. Thunderbird tags map to Outlook categories and stars map to a plain follow-up flag, which does not appear in the To-Do list. The same flag becomes a star on the way back. When a PST is exported, a `Star` category currently comes back as a tag named `Star`, not as a star.
- **Category colours.** Classic Outlook shows them in every PST that you open, each as the nearest of its 25 colours. See [viewing category colours](documentation/VIEWING-CATEGORY-COLOURS.md) and [how colours are stored](documentation/HOW-CATEGORY-COLOURS-WORK.md).
- **Message content.** Malformed MIME can result in missing attachments or skipped messages. Plain text generated from HTML is approximate.
- **Large folders.** In tests with 65,536 messages in one folder, ScanPST reported an index count error for both converter output and an Outlook-created control. An independent reader verified all rows in both files. See [test methods and results](documentation/TESTING.md).

## Report a problem

Open an [issue](https://github.com/ContinuMail/continumail-converter/issues) with the version, your system, the direction of the conversion and the warnings from the text report. Issues are public. Take out folder names, paths and addresses first. Never attach mail, PST or mbox files. Report a security problem [privately](SECURITY.md#reporting-a-vulnerability).

## Build and test

From the repository root, use the .NET SDK 10.0.4xx (for example 10.0.405) to build the engine and CLI and convert the included two-message sample. Use a fresh output path for each run.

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
