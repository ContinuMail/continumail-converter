# Command line and details

All commands and options of `mail2pst-cli`, its reports and exit codes, and details that also hold for the Windows app. For an overview and the downloads, see the [README](../README.md).

- [Command-line usage](#command-line-usage)
- [Conversion and export results](#conversion-and-export-results)
- [Configure an archive conversion](#configure-an-archive-conversion)
- [What the PST keeps, and a copy to give away](#what-the-pst-keeps-and-a-copy-to-give-away)
- [Convert Outlook PST to Thunderbird](#convert-outlook-pst-to-thunderbird)
- [Automation and reports](#automation-and-reports)
- [How mail metadata moves](#how-mail-metadata-moves-between-outlook-and-thunderbird)

## Command-line usage

The examples assume the downloaded executable is available on your `PATH` as `mail2pst-cli` (`mail2pst-cli.exe` on Windows). Replace the example paths with your own.

```sh
mail2pst-cli version
mail2pst-cli discover --input "profiles/example.default"
mail2pst-cli scan --input "archives/Inbox.mbox" --input "archives/Sent.mbox"
mail2pst-cli convert --profile "profiles/example.default" --output "out/profile"
```

- `discover` lists sources, folder mappings and discovery warnings as JSON. It does not count messages. Mail that the settings of Thunderbird or a link place outside the profile is included. `accountNotes` names each such place, and `result` says whether it was read. An old folder that such an account left in the profile is included too, so the same mail can be there twice; the Windows app leaves it out unless you select it. When you give it a folder above a profile, it uses that profile, or lists several in `profiles`.
- `scan` parses mbox files without creating a PST. The JSON result includes message counts, date ranges, raw file sizes (`sourceBytes`) and estimated output sizes (`bytes`). For long lists, use `--input-list paths.txt` with one path per line. With `--keep-going`, a file that cannot be read has `failed: true` and the others are still scanned.
- `convert --profile` discovers the profile and uses one output group by default. Use `--config` to specify conversion options.

### Conversion and export results

For `convert` and non-preview `export`, check the process exit code and the last JSON line.

| Exit | Event | Meaning |
| --- | --- | --- |
| 0 | `done` | `complete` or `complete-with-limitations` |
| 1 | `error` | Fatal failure. `outputs` lists files that were already finished and verified. Do not use files listed in `unverifiedOutputs`. |
| 2 | `cancelled` | The run was interrupted. |
| 3 | `incomplete` | `source-damaged` means the source itself is damaged. The output waits in `partial` until you accept it. |
| 4 | `incomplete` | `incomplete` means the converter omitted, changed or could not verify data, or that mail is not on this computer, or that Outlook has notes or journal entries. The output is held back in `partial`. You can accept it only if it is in `acceptablePartials`. That is so when only such items are missing, or when a mail or an item is right but for one small detail (`original-not-kept`, `calendar-reminder-clock`, `calendar-reminder-twice`). |

Both `done` and `incomplete` include `outcome`, `outputs`, the report path in `report`, and an `issues` array grouped by `code` and `origin` with a `count` for each pair. Converter issues take precedence over source damage. Issues of origin `unavailable` are mail that Thunderbird knows of and that is not on this computer. Those of origin `unsupported` are notes and journal entries of Outlook, which Thunderbird has no place for. For `convert`, `unavailable` holds their numbers: `messages` is exact, and `foldersUnknown` and `accountsUnknown` count folders and accounts whose content nobody knows. `lostLocally` counts mail that a local folder lists and its file does not have. It is not in `messages`, and it cannot be downloaded again, so look for a backup before you accept such an output. `conversionErrors` counts the issues of origin `converter`. `skipped` counts messages. Mailboxes, address books and calendars that could not be read are counted in `sourcesSkipped`, and PST folders in `foldersUnreadable`, because how much they held is unknown. In the report, `sources` names the folder behind each `source #N`. Profile discovery omissions can cause exit 4 even when every discovered message converted. Keep the originals and review the report before using partial output.

Files are written in a folder named `<Name>.partial-<id>` beside the destination. They get their final names only when the output is complete, and nothing is ever replaced. With several outputs, each one is judged on its own. `partials` lists the folders of outputs that were not published, and `leftovers` lists folders from earlier runs. A folder whose `state.json` says `Running` comes from a run that was stopped. Delete such folders yourself when you no longer need them. They contain mail.

To use an output after exit 3, or one that `acceptablePartials` lists after exit 4, read the report first and then accept what is missing:

```powershell
mail2pst-cli accept --partial "out/Archive.partial-<id>"
```

The files are published as `Archive (partial)`, and the report keeps its outcome and its list of missing items. An accepted output is never complete. Outputs with conversion errors cannot be accepted.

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

To split a group, set `maxSizeMB` on that group. Parts use names such as `Personal-1.pst` and `Personal-2.pst`. The size is an estimate. A part can exceed the target because the writer checks file size periodically and keeps each item together. A folder with more items than a PST folder can hold, usually more than a million, also continues in the next part.

Mail that you delete in Thunderbird stays in the mail file until its folder is compacted. By default the converter includes it. To leave it out, add `--no-deleted-mail` to `convert`, set `"dropExpunged": true` at the top level of the config, or choose **Leave it out** under **Deleted mail** in the Windows app. The first event of `convert` says which of the two applies (`deletedMail`), and the report counts the deleted messages. Mail in the Trash folder is not affected.

Files that you detached from a mail in Thunderbird are not in the mail any more, only their address is. Add `--detached-files-from <folder>` to put files that lie in that folder, or in a folder inside it, back into their mail. The files are read as they are now. Nothing outside the folder is read, and nothing is fetched from a server or the web.

### What the PST keeps, and a copy to give away

The converter keeps the original form of each mail in the PST, so an unchanged mail comes back byte for byte. Outlook does not show it. Three things follow from that:

- If you change or shorten a mail in Outlook, the export uses your change. The original form with the old text is still in the file, and someone with the right tools can read it.
- Outlook also leaves deleted and replaced content in the free space of a PST.
- If you copy a mail to another PST in Outlook, it keeps its content but may lose the original form. It is then exported as an equal mail, not as the same bytes.

**Saved searches.** Profile conversion keeps the criteria, search name, folder addresses and tag information in hidden PST records. This can include sensitive text and account names. Clear **Keep saved searches** in the profile options, pass `--no-saved-searches` to `convert`, or set `"includeSavedSearches": false` to leave them out. This setting is separate from keeping original mail.

Outlook gets a search folder only for supported criteria and an unambiguous scope in a single PST. Otherwise the definition is kept for export. No matching messages are copied into a new folder. When exporting, include all the folders the search uses. A missing folder or an unsupported Outlook edit can make the export incomplete.

**Reminders and tasks.** When Outlook opens the PST, its reminders ring, and its tasks and dated follow-up flags are in the To-Do List. Overdue reminders can ring at once. Clear **Show reminders and tasks in Outlook** in the profile options, pass `--no-todo-bar` to `convert`, or set `"includeToDoBar": false` to turn this off. The items stay in their folders with all their values.

A clean copy removes the hidden search records. **Visible Outlook search folders and their criteria remain.** Check those searches before sharing the file.

Before you give a PST to someone else, close Outlook and make a clean copy. In the Windows app, choose **Make a clean copy of a PST** on the first page, or use the CLI:

```sh
mail2pst-cli clean-copy --input "out/Personal.pst" --output "out/Personal to share.pst"
```

The copy has the same folders and items without the original forms, also in attached mail, and its unused space is overwritten. The converter compares every item before it names the copy finished. The first PST is not changed, and an existing file is not replaced. Mail from the clean copy is no longer exported byte for byte.

The copy still holds everything that Outlook can show, including the internet headers, Bcc receivers of mail you sent, user-defined fields and the Deleted Items folder. Delete what the other person must not see in Outlook first, and empty Deleted Items.

To store no original forms at all, add `--no-originals` to `convert`, set `"keepOriginals": false` at the top level of the config, or clear **Keep the original form of each mail** in the app.

### Convert Outlook PST to Thunderbird

This exports the mail, contacts, calendars and tasks of a Unicode PST. It needs v0.4.0 or later. Close Outlook and work from a copy of the PST.

In the Windows app, select **Outlook PST → Thunderbird / mbox** and choose the PST. Each checkbox selects the messages directly in that folder. Select child folders separately. Choose a destination outside any active Thunderbird profile. The app creates a subfolder named after the source file, such as `Personal-mbox`. Select **Show report** after export to locate the text report.

From the CLI, use a fresh output directory. The first command previews folder IDs, paths and message counts. The second exports all mail folders.

```sh
mail2pst-cli export --preview --input "archives/Personal.pst"
mail2pst-cli export --input "archives/Personal.pst" --output "out/thunderbird"
```

For a subset, add `--selection selection.json` to the export command. The file must contain the preview's `stamp` string and a nonempty `ids` array of numeric folder IDs. Preview again if the PST changes. Use **Cancel export**, Ctrl+C or a line containing `cancel` on standard input to stop before the output directory is published.

To see the mail in Thunderbird, choose **Tools > Import**, **Import from a Thunderbird profile** and **Choose a profile folder**, and select the output directory. Thunderbird restarts and shows an account with the name of the PST. Your own accounts and mail are not changed. Some folders show their real name once you have opened them. To undo the import, remove that account in **Account Settings**. Tags that the import added stay in the settings until you delete them there. Also remove it, and restart, before you import the same export again or after an import that was interrupted. Otherwise Thunderbird keeps showing the first one.

The result counts how many mails came back byte for byte (`originals`), and what became of signatures (`signatures`, for `smime`, `pgp` and `dkim`):

| Name | Meaning |
| --- | --- |
| `verified` | The content is the one that was signed with the certificate in the mail. Only S/MIME can have this. Whose certificate it is, and whether it was withdrawn, is not checked. |
| `cannotBeChecked` | The key is not in the mail, as with PGP and DKIM, or the signature cannot be read. The converter fetches nothing. For DKIM the content does match its checksum. |
| `invalidBefore` | It does not match, and the signed part is unchanged by the converter. |
| `changedInOutlook` | The mail was edited after it was converted. |
| `brokenByConversion` | The PST does not have the mail as it was signed. Outlook keeps text and files, but not their original spelling, so this is usual for DKIM in a PST that Outlook made. |

Signatures inside an attached mail are not counted.

The exporter writes one mbox file per mail folder to `Mail/ContinuMail` in the output directory and uses `.sbd` directories for subfolders. Add `--skip-empty` to leave out empty folders, also those for contacts, appointments and tasks. The example writes `out/thunderbird.export-report.json` and `out/thunderbird.export-report.txt` alongside the output directory. If those names are taken, the reports get the next free number. A report error leaves the exported mail in place.

The file `Outlook follow-up.ics` holds the follow-up flags that are more than a star, as tasks with the title, dates, reminder and text of the flag and a link to the mail. To use it, choose **Tools > Import**, **Import from a file** and **Import Calendars** in Thunderbird, and put the tasks in a new calendar. Delete that calendar to undo it. The file contains the subjects of the flagged mail, so think before you put it in a calendar that is shared or synchronised. Add `--no-follow-up-calendar`, or clear the choice in the app, to leave it out. Thunderbird does not show a reminder whose time has passed, unless **Show missed reminders for writable calendars** is on, or one that is more than a month away from the dates of its task. The report counts both.

Values of a contact that Thunderbird has no place for, such as your own fields, categories, a customer ID or the private mark, become lines at the end of its note, for example "Customer ID: 1234". Your own note stays above them. A conversion back to Outlook takes every unchanged line out again. A line that you changed or moved stays in the note as your text, and Outlook does not get the old value back for a line that you changed or deleted. Add `--no-contact-values-in-notes`, or clear the choice in the app, to leave the notes as they are.

When you convert the Thunderbird profile back to Outlook, each of these tasks becomes the flag of its mail again, with the dates, title, text and reminder that you last chose in the calendar. The mail is known by its content, so it is found again after sorting, moving and compacting. If the mail was changed or deleted, has another copy or lost its star, or if the task got something that a flag cannot hold, such as a category or a repetition, it stays an ordinary task (`follow-up-unmatched`). A text that you formatted, for example in bold, also keeps it a task. An exported folder that was never opened in Thunderbird gives the flags back from the file itself. In a Thunderbird profile only the calendar counts: what you did not import, or deleted there, does not come back. The report says so (`follow-up-not-used`), also when you left out the folder with the mail.

This operation reconstructs MIME messages from PST properties. Contacts, appointments and tasks are exported beside the mail ([below](#exported-contacts-and-calendars)). Notes and journal entries are not: Thunderbird has no place for them, so the result is incomplete (`notes-left-out`, exit 4) and stays in the `partial` folder. If nothing else is wrong, `acceptablePartials` lists it and you can accept it. Items of an unknown kind (`non-mail-folder-excluded`) hold the result back. Check the reports for skipped messages, missing or damaged attachments and attached Outlook items. A contact, appointment or task that is attached to a mail becomes a `.vcf` or `.ics` file on that mail. A note, a contact group or another kind of item keeps only its title, text and attachments (`embedded-item-partial`, exit 4). If nothing else is wrong, `acceptablePartials` lists the result and you can accept it. For Exchange addresses the exporter looks for the internet address that the PST stores with the same directory entry, also in its other mail and contacts. If the PST has no author, or no recipients at all, it reads the stored From, or To and CC, headers. A person with a name but no address keeps the name alone, and that is reported. A role that is empty in the PST while other recipients are present stays empty. It does not guess addresses from names, merge a partial list with a header or restore BCC from transport headers. Other stored internet headers are exported unchanged and in their original order. If a stored header disagrees with the PST, the PST wins. A follow-up flag with dates, a reminder, a text or a colour is a star on the mail and a task in `Outlook follow-up.ics`, described above, and each one is reported. Check warnings for unresolved recipients and verify reply addresses before using exported mail. Messages with only a compressed RTF body are converted to HTML and plain text, and formatting may differ.

<a id="exported-contacts-and-calendars"></a>
**Contacts, calendars and tasks.** Each folder with contacts becomes an address book. Each folder with appointments or tasks becomes a calendar, in one `.ics` file in the folder `Calendars` of the export. It does not matter what kind of folder it is. They come along when you import the export into Thunderbird as a profile, and have the name of their folder in Outlook. Thunderbird has no folders for them, so a folder inside another one has both names, such as `Customers / Old`, and a conversion back to a PST makes one folder with that name. Thunderbird copies address books, but **opens calendars where they are**: keep the exported folder in its place, because Thunderbird also saves your changes there. If you would rather have the appointments in a calendar of your own, choose **Tools > Import**, **Import from a file** and **Import Calendars**, and pick the `.ics` file. What is in Deleted Items is exported too, but its calendar is switched off, so nothing rings, and its contacts are not proposed when you write mail.

### Automation and reports

`convert` writes one JSON event per line to standard output. Send `cancel` on standard input or press Ctrl+C to request cancellation. After an interrupted run, completed parts are in the folder named in `partial`. The [exit codes](#conversion-and-export-results) are the same for `convert` and `export`.

The output directory contains `conversion-report.txt` and `conversion-report.json`. Earlier reports are kept, and later ones are numbered. Reports and diagnostic output can include local paths, folder names and message details. Redact sensitive information before sharing them. See [security and privacy](../SECURITY.md).

## How mail metadata moves between Outlook and Thunderbird

When writing a PST, ContinuMail can read Thunderbird’s Mork-based `.msf` folder indexes alongside the mbox files to recover flags, tags and junk status. A standalone mbox may have less metadata.

When exporting a PST, ContinuMail reads Outlook MAPI properties and reconstructs MIME messages. It writes message state and category keywords into Thunderbird-compatible `X-Mozilla-*` headers. Thunderbird builds its own `.msf` indexes when it reads the exported folders. The export writes a small one for folders whose file has another name and for saved searches. See [conversion fidelity](CONVERSION-FIDELITY.md) for the field mappings and limitations.
