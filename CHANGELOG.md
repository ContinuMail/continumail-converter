# Changelog

All notable changes to ContinuMail Converter are documented here.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.4.1] — 2026-12-28

### Fixed
- Mail that Thunderbird keeps outside the profile is found and converted by itself: in another folder, on another drive or network share, or behind a link of Windows. Before, the program showed the empty old folders with 0 messages. Only mail is read there. An old folder that is still in the profile is in the list, but not selected, because it often has copies of the same mail. When the place is not connected, the program says so, and the other mail can still be converted ([#121](https://github.com/ContinuMail/continumail-converter/issues/121)).
- Accounts whose folders overlap: an account inside the folder of another keeps its own mail, in any order of the settings. A folder of two accounts, or one reached through a link, is converted once, and never gets the address of the wrong account.
- Settings of Thunderbird that are damaged or held by another program are reported, because mail in another place can then be missing. This is also so when a damaged line no longer shows what it was about, an account has lost the line with its place or its server, or the file is empty. A profile without this file gets a note. Documents beside moved mail are not named in the report.
- The Windows app lists a profile whose only mail is in another place, and does not count the search copies of Windows as mail when it selects a profile.
- The place for the result is checked before the work starts: a drive that is not connected, too little space where that is certain, and a folder inside the Thunderbird profile, where nothing may be added. On a drive with the format FAT32, a PST is split before it reaches 4 GB.
- A chosen mail file that is locked, or has data but no mail, is no longer shown as an empty folder. "Skip empty folders" left it out without a word.
- When a folder changed between the scan and the conversion, the report says so. With fewer messages than in the scan, the result is not called complete.
- A file beside moved mail that another program holds open is reported without its name, because it could be mail. Other files there are not named at all.
- An account that Thunderbird no longer shows does not count anymore, although its settings are still there: its folder is not read, and it takes no address away from another account. The app and the report say that the folder is there.
- The same is true for accounts that an administrator once added and the user removed, and when the list of accounts is empty.
- Calendars and address books of an account that is not selected stay out of the PST. They were added to it. The preview of a combined PST lists the calendars and address books that it gets.
- When one PST has the name that a part of another would get, such as `mail.example.com-1`, the parts are called `mail.example.com-part1` and so on. The conversion stopped halfway.
- A calendar in a file belongs to no account, also when the name of its folder has an address in it.
- When Thunderbird only cleared deleted mail out of a folder after the scan, and deleted mail is left out, the result is complete.
- The result cannot be put into a profile or a folder where Thunderbird keeps mail, also when the profile has all its mail in another place. A folder of another program with a file called `prefs.js` is no longer taken for a profile.
- The list of profiles names only the accounts that Thunderbird shows. The note about the folder of a removed account names that folder, and equal notes are shown once.
- An old folder of an account that was removed from Thunderbird no longer makes the result partial, when no mail of that account is on this computer. The result is complete, with a note, and the text report names the folder. When it is not certain that the account was removed, nothing changes.
- Moved mail is also found when the profile is opened through a link, or was copied to another place on the computer.
- The hidden links that Windows keeps in the documents, such as "My Music", no longer make a result partial.
- An old folder of a removed account that has some mail is converted, and mail that was never downloaded is only noted.
- A zip, document, picture or text of your own among the mail files, and an empty local folder whose mail file is gone, are only noted. A file that can be a damaged mail file still makes the result incomplete.
- Calendars that are only online are named before the start, and counted in the result. The app said nothing about them, and the command line held the result back. A calendar whose file is missing, or on a drive or network that was not read, still makes the result incomplete.
- When the folder "Mail" or "ImapMail" is chosen in place of the profile, tags have their own names and colours.
- Two old folders of accounts on one server have a note each.
- With one PST for each account, contacts are in a folder with the name of their address book.
- A folder called "Mail" with a copy of `prefs.js` in it is read, with the mail in it and the mail in other places. A mail file that a config lists twice for one PST is refused. A name that is taken, also by a folder, is found before the work starts, and the message no longer advises to remove a file.
- The profile of Thunderbird from the Microsoft Store is found, and so is mail that it keeps in another place. The list says which profile is of that version. So are profiles that Thunderbird's own list does not name, or whose list has a character that is not UTF-8.
- The list of profiles shows how much mail each one has and when it was last used, and an old profile is no longer chosen when another one is in use.
- Somebody who chooses the folder above a profile, such as "Thunderbird" or "Profiles", gets the profile, or a choice when there are several.
- One folder that cannot be read no longer ends the scan of all others.
- A saved search on an account that Thunderbird keeps in another place is converted too.
- A POP and an IMAP account of the same server each get their own folder. Their mail was put into one.
- An account that shows no mail always comes with a reason, also when other accounts have mail.
- A mail file in OneDrive is read like any other. It passed for a link and was left out.
- Calendars are converted on a computer whose language writes dates or clock times in another way, such as Finnish, Swedish, Arabic or Thai. The result was held back.
- One mail whose start was overwritten, for example by a fault of the disk, no longer stops the whole conversion ("Conversion failed"). It is converted like the others.
- Such a mail keeps the values that only Outlook has when it is exported and converted back. They were left out.
- A conversion to a PST is no longer held back by a mail that lost nothing: one with an address in the old form that names servers on the way, a sender field that names nobody, a server time before 1601, or a report that was cut off after its header.
- One mail with an oddly written field, such as a comment after its Message-ID or a date that no program can read, no longer holds back a whole export. The mail was given back byte for byte, but the check read the field in another way and called it changed.
- On macOS and Linux, a mail folder that is a link to another one is read once, also when there are more links on the way to it.
- On macOS, PSTs whose names differ only in capitals no longer stop a conversion that is split into parts.
- On macOS and Linux, the names of time zones in a PST no longer follow the language of the computer.

## [0.4.0] — 2026-12-27

This is what a user of 0.3.4 notices. Every single change is in [CHANGELOG-0.4.0-details.md](documentation/CHANGELOG-0.4.0-details.md).

### Added
- Export a PST to Thunderbird, in the Windows app and with `export`: mail, contacts, contact groups, appointments and tasks. The result is a folder that Thunderbird imports as an account of its own. Based on [#80](https://github.com/ContinuMail/continumail-converter/pull/80).
- Preview the folders of a PST with their counts, and export only the ones you choose.
- Give a mail back byte for byte when it was not changed in Outlook. The PST keeps the original form for this (`--no-originals` leaves it out). Not for a mail file with only CR line ends and for header fields of more than 16 MB: the report names them.
- Open every PST and every exported mailbox, address book and calendar again and compare it with its source. A result with a difference that is not explained is held back. `accept` or the app releases a result in which only damaged mail, mail that was not downloaded, or notes and journal entries of Outlook are missing.
- Convert Maildir folders, saved searches, calendars that are `.ics` files, newsgroups that are stored on this computer, and address books with their own file names.
- Report mail that Thunderbird has not downloaded, and keep the rest as a partial conversion when you want it.
- Put detached attachments back into their mail with `--detached-files-from`.
- Make a copy of a PST to give away with `clean-copy`. It has no hidden originals and no remains of deleted and edited text. The Deleted Items folder, Bcc receivers, internet headers and user-defined fields stay in it.
- Choose in the app whether to include deleted mail, original forms, saved searches, reminders, unused categories and contact values in notes. Each choice says what it costs.

### Changed
- Run on .NET 10. The packaged programs still need no installed .NET.
- Include empty folders in both directions. They can be left out.
- A Thunderbird star becomes an Outlook flag, no longer a yellow category "Star".
- Attached mail is a message of Outlook, no longer an `.eml` file.
- Reminders ring and tasks are in the To-Do List of an opened PST without further settings (`--no-todo-bar` turns it off).

### Fixed: mail to Outlook
- Keep mail that the index of Thunderbird does not list, mail behind a damaged or very large one, and mail with thousands of recipients.
- Read text, subjects and names in the character set that they are really in, also Chinese, Japanese and Korean, and report what is not certain.
- Show the text parts of a mail in their order, with the pictures at their place. What Outlook has no form for is a file of the mail.
- Convert signed and encrypted mail, meeting invitations, delivery reports and read receipts as what they are.
- Keep read state, stars, tags with their colours, replied and forwarded marks, priorities, receipts and expiry dates.
- Show the recipient in the lists of Sent and Drafts.
- Read the labels of Google Takeout in more than 40 languages.
- Keep people without an address, groups of addresses, several authors and the sender beside the author.

### Fixed: contacts, calendars and tasks to Outlook
- Keep the values of a contact: in the field that Outlook has for it, else in a user-defined field. Keep large photos, certificates, and mailing lists as contact groups. A photo in a format that Outlook does not show, such as WebP, is kept and reported.
- Show repeated appointments and tasks on the same dates as Thunderbird, with their changed and deleted dates and the right time after a clock change. What Outlook has no pattern for becomes several items. The report names those, and the dates or reminders that it cannot have right.
- Remind at the same time as Thunderbird, for the next 20 years where a clock change matters, and not again for reminders that were closed.
- Keep the people of a meeting, their answers, and whose meeting it is.
- Keep what Outlook has no field for in user-defined fields.

### Fixed: PST to Thunderbird
- Export attached mail, linked files, objects inside formatted text, S/MIME mail in its signed form, and people of Exchange with their internet address where the PST has it.
- Keep the formatting of mail in Outlook's own format (RTF).
- Keep the exact name of every folder.
- Leave out only the unreadable part of a damaged PST, and say what it was.

### Fixed: program
- Remove unfinished files after an error, a full disk or a cancelled conversion.
- Closing the app no longer breaks off a running conversion. Cancel it first.
- Use less memory for large attachments and large mailboxes, and take less time for many folders and saved searches.
- Go on in a second PST when a folder has more mail than a PST folder can hold, usually more than a million.
- Leave out only the mail that is damaged, also when it contains itself. Say that a PST is damaged where the program stopped or did not end.

### Known limitations
- Notes and journal entries are not exported. A PST that has any gives a result that is not complete. You can keep it when nothing else is missing.
- A repeated task without an end from another time zone can become several tasks in Outlook, and can end after 60 years.
- Thunderbird opens the exported calendars in the export folder. Keep that folder in its place.
- See [CONVERSION-FIDELITY.md](documentation/CONVERSION-FIDELITY.md) for everything that Outlook or Thunderbird cannot show. The report names what applies to your files.

## [0.3.4] — 2026-12-17

### Added
- **The original Internet headers now come across**
  ([#122](https://github.com/ContinuMail/continumail-converter/issues/122)). Each message's top-level header block —
  `Received` trail, `Return-Path`, authentication results, list headers and the rest, with their
  original folding — is written to `PidTagTransportMessageHeaders`, so Outlook's *Internet headers*
  view (File → Properties) is populated instead of empty. Thunderbird's own `X-Mozilla-*`
  bookkeeping lines are left out, since they were never part of the delivered message.
- **Reply-To addresses are preserved**
  ([#122](https://github.com/ContinuMail/continumail-converter/issues/122)). A message's `Reply-To` header is now written as
  `PidTagReplyRecipientEntries` / `PidTagReplyRecipientNames`, so replying in Outlook goes to the
  address the sender asked for rather than falling back to the From address.

### Changed
- Each output group now produces one PST by default. Select a split size in the
  desktop app or set `maxSizeMB` in the CLI configuration to create numbered parts.
  Existing configurations with an explicit size keep their split behavior.
- **Received time now comes from the message's delivery trail**
  ([#122](https://github.com/ContinuMail/continumail-converter/issues/122)). `PidTagMessageDeliveryTime` is
  taken from the topmost `Received` header with a readable date, instead of repeating the `Date`
  header, so Outlook's *Received* column shows when the mail arrived rather than when the sender's
  clock said it was written. Sent time (`PidTagClientSubmitTime`) is still the `Date` header.
  Messages without a `Received` header — Sent-folder copies, for example — keep using `Date` for
  both, and a message with no `Date` header but a `Received` trail now gets that time instead of
  the moment of conversion.

### Fixed
- The mbox reader accepts individual headers up to 64 KiB. This keeps messages
  with long folded headers that exceed MimeKit 5’s 16 KiB default.
- The desktop preview now reports the affected folder when a profile scan returns no
  result or finds zero messages in a file with data. This prevents the default
  skip-empty option from silently dropping those folders.
- Leading blank lines before a recognized mbox envelope no longer count as a message.
  The first message's byte offset now accounts for a UTF-8 byte order mark and leading
  blank lines when matching Thunderbird index entries.
- Appending to a persisted XXBlock now refreshes its child XBlock reference after copy-on-write reallocates it, keeping large data trees readable.
- **A message with unusually bulky properties no longer needs an Inbox Repair Tool pass**
  ([#123](https://github.com/ContinuMail/continumail-converter/issues/123)). When a
  message's property heap grew past one 8 KB data block — several medium-sized values together,
  such as a long `References` chain alongside short plain-text and HTML bodies — its stored size
  (`PidTagMessageSize`) was measured before the block padding applied on save, so it was smaller
  than the on-disk size and `scanpst` reported *"Contents Table … row doesn't match sub-object"*
  for that message. The size is now measured after the padding.
- **Senders and recipients without a display name are no longer blank**
  ([#124](https://github.com/ContinuMail/continumail-converter/issues/124)). An address written as
  plain `user@example.com` or `<user@example.com>` — the usual form in automated mail — was stored
  with an empty display name instead of falling back to the address. The message's To/Cc line came
  out empty, or with empty slots (`Ann; ; Bob`) that `scanpst` flagged as a minor inconsistency,
  and the sender name was blank. These now show the email address.

### Contributors
- Thank you to [@lucabravi](https://github.com/lucabravi) for fixing a stale block reference
  when appending data to large PSTs ([#107](https://github.com/ContinuMail/continumail-converter/pull/107)).
- Thank you to [@ckthorp](https://github.com/ckthorp) for fixing message sizes and blank
  display names, and for preserving Internet headers, Reply-To addresses and delivery times
  ([#125](https://github.com/ContinuMail/continumail-converter/pull/125),
  [#126](https://github.com/ContinuMail/continumail-converter/pull/126),
  [#127](https://github.com/ContinuMail/continumail-converter/pull/127)).

## [0.3.3] — 2026-07-23

### Security
- Updated the bundled SQLite library to a non-vulnerable release and synchronized the third-party
  attribution ledger with the shipped dependency versions.

### Changed
- **A Thunderbird-starred (Marked) message now converts to a yellow "Star" category instead of an
  Outlook follow-up flag.** Previously every starred message was written with a follow-up flag,
  which places it in Outlook's To-Do list. For a Gmail account synced over IMAP the same message
  appears under each of its labels, so one starred email became several red To-Do entries,
  cluttering the list. The star (read from the Thunderbird `.msf` index, or an inline
  `X-Mozilla-Status` header) is now surfaced as a "Star" category — baked into the master category
  list in yellow so it renders in colour — added alongside any existing Thunderbird tags rather than
  replacing them.

### Fixed
- **Desktop: selecting a Thunderbird folder export now discovers extensionless mbox files and nested
  `.sbd` folders.** Previously **Select folder** checked only immediate `*.mbox` files, so an
  ImportExportTools NG export could be reported as empty and its subfolder hierarchy was ignored.
  Folder selection now remains on the `.mbox files` source view, previews the discovered hierarchy
  before scanning, uses the same content-sniffing discovery pipeline as profile conversion, and
  preserves the discovered tree in the PST.
- **A corrupt, truncated, or pathologically deep-nested Thunderbird `.mab` (Mork) address book is
  now recorded as a skipped contact instead of aborting the whole conversion.** Previously a Mork
  parse failure propagated out of the address-book reader and stopped the run (discarding all other
  mail, contacts, and calendar output), and a maliciously deep-nested `.mab` could crash the
  process with a stack overflow. Such a book is now skipped with a recorded reason and the run
  completes.
- A recurring event with two overrides on the same day no longer aborts the conversion — the
  duplicate override is dropped with a warning and the event still converts.
- A single pathologically large message in an mbox is now skipped (and noted in the conversion
  report) while the rest of the mailbox still converts, instead of aborting the conversion of every
  later message.
- Converting to a directory that already contains the output PST now stops immediately with a clear
  message instead of overwriting it, so a cancelled or failed re-run can no longer destroy a
  previously converted file. Remove the existing file or choose another output directory to proceed.
- A Thunderbird mail folder whose name isn't a valid Outlook folder name (for example a leading
  space or a reserved Windows device name) is now adjusted to a valid name, with a warning, instead
  of aborting the whole profile at validation.
- In folder-per-source (mirror) mode, two source files that would map to the same folder name — for
  example `Project.v1` and `Project.v2` — are now kept as distinct folders (`Project`, `Project (2)`)
  with a warning, instead of silently merging into one.
- **Desktop: a per-account PST name that is a reserved Windows device name with an extension** (for
  example `AUX.2024`) no longer aborts a multi-account conversion; such names are prefixed to a safe,
  valid file name.
- A configuration whose output group lists contacts but no mail sources (`sources: null`) now
  converts normally instead of failing with an opaque "Object reference not set" error.
- `maxSizeMB` is now capped at 50 GB and validated, so an extreme value can no longer overflow into
  a negative or garbage size limit (which previously produced one PST per message).
- A recurring event with an astronomically large `COUNT` (for example 100,000,000) no longer risks
  exhausting memory; the recurrence is degraded with a warning instead of enumerating the entire
  series just to find its last instance.
- A contact address whose only populated part is a PO Box (or a building/suite in the extended
  address field) is now preserved — folded into the street line — instead of being silently dropped.
- **Desktop: closing the app during a conversion or scan no longer leaves the background engine
  process running or its temporary config/input file on disk.** The app now stops the engine and
  cleans up when it exits.
- **Desktop: cancelling a conversion now force-stops the engine if it doesn't respond within a few
  seconds**, and a stuck scan can be cleared instead of blocking further scans for the rest of the
  session.

## [0.3.2] — 2026-07-08

### Fixed
- **Scanning a large Thunderbird profile no longer fails with "The filename or extension is too
  long. (os error 206)"**
  ([#66](https://github.com/ContinuMail/continumail-converter/issues/66)). The desktop app passed
  every discovered mail folder to the engine as a command-line argument, so profiles with roughly
  250+ folders exceeded Windows' 32,767-character command-line limit and the scan could not even
  start. The app now hands the folder list to the engine through a temporary file, via a new
  additive `scan --input-list <file>` CLI flag (one path per line; combines with the existing
  repeatable `--input`).

## [0.3.1] — 2026-07-08

### Fixed
- **Converted PSTs now pass `scanpst.exe` (Microsoft's Inbox Repair Tool) with zero findings.**
  Previously every written message tripped scanpst's contents-table cross-check
  ("row doesn't match sub-object" → *errors were found, repair*), because the writer stored a
  legacy-formula `PidTagMessageSize` instead of the on-disk size scanpst recomputes. Five further
  real-corpus findings fixed alongside: attachments now carry `PidTagRenderingPosition` and an
  attachment-object-size `PidTagAttachSize`; recurrence-exception sub-objects store their true
  on-disk size; the category-list FAI message is allocated with the associated-message node type;
  and subjects are sanitized (control characters stripped) and capped at the 255-char MAPI limit.
  A full 16,000-message real-profile conversion — mail, calendar, tasks, contacts — now scans
  completely clean: zero findings in the scan log, the same verdict scanpst gives Outlook's own
  freshly-created data files, and a scanpst *repair* pass changes zero bytes.
- **Messages whose only attachments are inline (CID) images now set `MSGFLAG_HASATTACH`**, as
  MS-OXCMSG specifies and scanpst enforces. Such messages show a paperclip in classic Outlook's
  message list — the same behaviour Outlook itself exhibits for mail received with inline images.
  (Previously the flag was cleared to avoid the paperclip, which made every such message a
  scanpst repair-required finding.)
- **Converted PSTs larger than ~2 GB now also pass `scanpst.exe` cleanly.** The Free Page Map
  (FPMap) allocation page — which only exists once a store grows past ~2 GB — was written at the
  wrong slot of its allocation interval, which orphaned it and let a message block overwrite the
  location `scanpst` validates it in; the header free-space counter (`cbAMapFree`) also drifted at
  that scale. The FPMap is now placed correctly and `cbAMapFree` is recomputed from the allocation
  bitmaps at close, so a real 3.8 GB profile conversion scans with zero findings. (Smaller PSTs
  were already clean — this only surfaced at multi-gigabyte scale.)
- **Converting a Thunderbird/IMAP account whose folder is named "Deleted Items" no longer aborts
  the run.** A source folder matching a name the blank store already seeds was rejected mid-
  conversion; those folders are now adopted, so the account's deleted mail lands in the PST's
  Deleted Items folder.
- **Desktop: the conversion progress bar now tracks the percentage accurately.** During large
  conversions the bar lagged far behind the number; it now advances in step with it.

### Changed
- **Desktop: the Review step lists the largest folders first**, so big inboxes are at the top and
  empty or skipped folders sink to the bottom.

## [0.3.0] — 2026-07-07

### Added
- **Converted PSTs now carry Outlook category colours intrinsically.** The master category list —
  mail tags resolved from the Thunderbird profile plus calendar/task categories — is baked into
  every output PST as an `IPM.Configuration.CategoryList` associated (FAI) message in a top-level
  "Calendar" folder (created for this purpose on mail-only conversions that have none). Colours
  render in classic Outlook **when the PST is your primary/default data store** — Outlook reads the
  master category list from the default store only, so opening the PST as a *secondary* data file
  shows the category names without colour.
- **Thunderbird contacts now convert to PST.** Address books become Outlook contacts (real contact
  cards, not mail items), carrying names, company/department, job title, all phone types, home/business
  addresses, birthday, websites, notes, custom fields — **and contact photos**. Both modern Thunderbird
  (the `abook*.sqlite` address books, read via their stored vCard) and legacy `.mab` address books are
  supported. When you convert a Thunderbird profile, contacts are included automatically; a
  `--no-contacts` flag (and a future GUI toggle) opts out. Contacts land in an `IPF.Contact` folder per
  address book and validate cleanly in Outlook and `scanpst.exe`.
- **Thunderbird to-dos now convert to PST.** Tasks from a Thunderbird calendar store
  (`local.sqlite`/`cache.sqlite`) become Outlook tasks (`IPM.Task`) in a per-calendar Tasks folder,
  carrying subject, start/due/completed dates, status, percent-complete, priority, sensitivity (incl.
  Private), reminder, body, and categories. Tasks are included automatically when you convert a profile;
  a `--no-tasks` flag opts out.
- **Thunderbird calendar events now convert to PST.** Events from a Thunderbird calendar
  store (`local.sqlite`/`cache.sqlite`) become Outlook appointments (`IPM.Appointment`) in a per-calendar
  Calendar folder, carrying subject, start/end with **timezone**, **all-day**, location, busy/free, sensitivity
  (incl. Private), importance, body (plain **and** HTML), categories, and reminder. Events are included
  automatically when you convert a profile; a `--no-appointments` flag opts out.
- **Meeting attendees now convert to PST appointment recipients.** Events with attendees become proper
  Outlook meetings (`IPM.Appointment` with meeting-request state). Required, optional, and resource
  attendees map to the correct MAPI recipient types (To/Cc/Bcc); the organizer is recorded in the
  organizer field and as an organizer-copy recipient row. Per-attendee PARTSTAT (accepted/declined/tentative
  etc.) maps to both `PidLidResponseStatus` and the track-status column on each recipient row.
  Attendee-free events remain plain appointments (no meeting state, no extra properties).
- **Recurring appointments now convert to PST.** Daily, weekly, monthly, and yearly recurrence rules
  from Thunderbird calendar events become proper Outlook recurring appointments (`IPM.Appointment`)
  with a `PidLidAppointmentRecur` blob. EXDATE-deleted occurrences are encoded as deleted-instance
  dates. Overridden occurrences become embedded exception attachments (modified instances).
  Timezone definitions (IANA → Windows mapping) are written to `PidLidTimeZoneStruct` and
  `PidLidAppointmentTimeZoneDefinitionStartDisplay` so Outlook displays occurrences in the correct
  local time. All-day recurring events carry both a recurrence blob and `PidLidAppointmentSubType`.
  Unsupported patterns (BYSETPOS, multi-RRULE, etc.) degrade gracefully to a single occurrence with
  a warning rather than being skipped.
- **Recurring tasks now convert to PST.** Daily, weekly, monthly, and yearly recurring to-dos become
  proper Outlook recurring tasks (`IPM.Task`) carrying a `PidLidTaskRecurrence` pattern, so Outlook
  regenerates the next occurrence when you complete one. A recurring task with deleted or overridden
  occurrences, a completed recurring task, or an unrepresentable rule is written as a single task with
  a warning rather than being dropped.
- **Calendar and task attachments now convert to PST.** File attachments on Thunderbird events and to-dos
  are written into the appointment/task as normal Outlook attachments. Embedded/inline attachments are
  decoded and attached; a **remote-URL** attachment (e.g. a Google-Drive link) is preserved as a link in
  the item body — the converter **never fetches from the network**; and a **local-file** attachment is
  embedded only when the file still exists and resolves **inside the Thunderbird profile** (symlinks and
  out-of-profile paths are refused), otherwise its reference is preserved in the body with a warning.
- **Online-meeting join links are preserved.** When a Thunderbird event carries a Microsoft Teams or
  Google Meet link, the join URL is kept clickable in the appointment body. (Classic Outlook — which is
  what opens a local PST — has no separate "Join" button; the link in the body is what actually works.)
  Ordinary links in an event are left as-is and never misidentified as an online meeting.
- **Cached Exchange meetings keep their identity.** For events synced from an Exchange/Microsoft 365
  calendar, the meeting's global object identifier is carried across (`PidLidGlobalObjectId` /
  `PidLidCleanGlobalObjectId`) so Outlook recognises it as the same meeting. Local calendar events are
  unaffected — Outlook assigns identity on demand as usual.
- **Item relations are preserved.** Thunderbird `RELATED-TO` links between calendar items — which have no
  native Outlook equivalent — are preserved as a readable note appended to the item body, with a warning,
  rather than being silently dropped.
- **The desktop app now converts calendars, tasks, and contacts — each routed to the right PST.** The
  profile Options screen gains an **"Also convert"** group with Calendar events / Tasks / Contacts toggles
  (default on, with live counts that grey out when a type has nothing to convert). In multi-account (split)
  mode, each calendar and address book is written into the PST of the **account it belongs to**; local
  items — a local calendar (e.g. your "Home" calendar), the Personal Address Book — go to a **Local
  Folders** PST, created automatically even when Local Folders has no mail of its own. The Options
  **Preview** shows exactly which PST each calendar/contact list will land in *before* you convert (with a
  note if a calendar belongs to an account you didn't select), and the results screen breaks the run down
  per type — Mail / Calendar / Tasks / Contacts — with progress shown per phase. Single-PST and combined
  outputs put everything in the one file, unchanged.
- **Calendar and task categories carry the same colours Thunderbird shows.** The baked-in master
  category list (see above) covers calendar/task categories too, each with the colour Thunderbird
  shows for it — a profile colour override if one exists, otherwise Thunderbird's own computed default
  (Thunderbird derives default category colours from the category name; the converter reproduces that
  computation exactly). Where a mail tag and a calendar category share a name, the mail tag's colour
  wins. Per-calendar *source* colours (the swatch next to a calendar's name) are never mistaken for
  category colours.

### Removed
- Removed the `import-colours` and `outlook-profiles` CLI commands and the desktop one-click
  colour-apply flow. Category colours are now baked directly into the converted PST instead (see
  Added), so no separate Outlook step is needed.

### Fixed
- Mail folders whose names start or end with a dot (for example a Thunderbird `.Trash` folder) now convert
  instead of being skipped — the folder-name handling no longer rejects leading or trailing dots. Export
  succeeds and the folders import into Outlook cleanly.

### Internal
- Desktop calendar/tasks/contacts wiring: engine `discover` now emits a per-item `accountId` for each
  calendar and address book, resolved by matching the calendar's `prefs.js` registry URI / an address
  book's CardDAV URL against the discovered accounts (email-first with a URL-decoded and **boundary-guarded**
  compare so a shorter local-part can't substring-match a longer one, then a normalized exact/subdomain host
  match; any ambiguity resolves to "local" rather than guessing). The frontend routes each item by that id
  through a single shared `routeAlsoConvert` used by **both** the config builder and the Options preview
  (so the preview can never disagree with what is written), synthesizing a PIM-only "Local Folders" output
  group when a local item has no existing Local Folders PST. `ConfigValidator` accepts such a
  sources-empty, calendars/contacts-only output group; the CLI event contract is unchanged (`schemaVersion`
  stays 1 — `accountId` is additive).
- New contact pipeline (`ContactRecord` model, SQLite + Mork readers, a shared vCard mapper, and an
  `IPM.Contact` writer) added as a distinct write phase that reuses the existing PST size-split,
  checkpoint, and reporting machinery. Reading is **vCard-first** (modern Thunderbird stores rich contact
  detail only in a per-card vCard blob) with the denormalized index rows as a fallback, so a malformed or
  sparse card still yields a usable contact. Adds two pinned, GPL-compatible NuGet dependencies —
  `Microsoft.Data.Sqlite` and `FolkerKinzel.VCards` (both MIT-family) — recorded in `NOTICE`. The
  independent `pst-validate` round-trip gate now covers contact folders.
- New task pipeline (`TaskRecord` model, `CalendarTaskMapper` over the SQLite calendar reader, an
  `IPM.Task` vendor factory + `TaskWriter`) added as a distinct write phase reusing the shared
  precreation / size-split / checkpoint / reporting machinery. The MAPI property recipe (absolute task
  reminders, date-only start/due, the completed-task recipe, `PidLidPrivate` coupling, percent as
  `PtypFloating64`, `Keywords` categories) was pinned against a real Outlook task export. The independent
  `pst-validate` round-trip gate now covers `IPF.Task` folder counts.
- New appointment pipeline (`AppointmentRecord` model, `CalendarEventMapper` over the SQLite calendar
  reader, an `AppointmentWriter` driving the vendored `SingleAppointment` MS-OXOCAL substrate) added as a
  distinct write phase reusing the shared precreation / size-split / checkpoint / reporting machinery. The
  MAPI recipe (timezone-definition blobs, all-day local-midnight semantics, minutes-before reminder delta,
  busy/free, `PidLidPrivate` coupling, HTML/ALTREP body) was pinned against a real Outlook appointment
  export; timezones resolve cross-platform without the Win32 registry. The independent `pst-validate`
  round-trip gate now covers `IPF.Appointment` folder counts.
- Meeting attendee pipeline: `AppointmentAttendee`/`AttendeeKind`/`AttendeeResponse` model from
  `cal_attendees` rows; `AppointmentWriter.WriteAttendees` sets recipient rows (`MAPI_TO`/`CC`/`BCC`),
  organizer fields, meeting-request object type/subtype, and per-recipient track-status via a vendored
  `PidLidResponseStatus` registration. Case-insensitive email dedup (attendees vs organizer). Attendee-only
  events with no valid email are skipped with a warning; organizer-only events (zero attendees) remain
  plain appointments. Received-meeting response status is deferred (requires identity resolution).
- Recurrence pipeline: a shared `RecurrenceMapping` translates iCal `RRULE`/`EXDATE` into a typed
  `RecurrenceSpec`, consumed by both the appointment writer (the full `PidLidAppointmentRecur` blob with
  deleted/modified instances, embedded exception attachments, and IANA→Windows timezone definitions) and
  the task writer (the bare MS-OXOCAL `RecurrencePattern` prefix for `PidLidTaskRecurrence` +
  `PidLidTaskFRecurring`, split out of the vendored appointment serializer). Both blob encodings are
  byte-gated against real Outlook ground-truth exports. Unrepresentable rules and task-level exceptions
  (EXDATE/RDATE/overrides, completed-recurring) degrade to a single item plus a warning — counted as
  converted, never silently dropped. The independent `pst-validate` gate confirms recurrence adds no
  phantom folder items.
- Edge-fidelity pipeline: the mail and contact attachment writers were consolidated into one shared
  `AttachmentWriter` (behavior-preserving), which the calendar/task writers reuse. A pure, root-aware
  `CalendarAttachmentResolver` classifies each iCal `ATTACH` into embedded-bytes / in-profile-file /
  link-only, enforcing the security boundaries (no network fetch, no path traversal, symlinks refused,
  oversized attachments degraded to a link). Link-only attachments and preserved `RELATED-TO` relations
  share one dedup-aware `CalendarBodyAppendix` applied to both the plain and HTML body. `GlobalObjectId`
  is hex-decoded verbatim from the cached-Exchange source id (never synthesized). Online-meeting handling
  writes no native props by design — docs confirm classic Outlook renders no Join affordance from them,
  so the join URL is preserved in the body. Unicode round-trip locks and an opt-in real-corpus smoke pin
  the behavior.

## [0.2.3] — 2026-06-28

### Added
- **The command-line converter now runs on Linux and macOS**, not just Windows. The engine is fully
  cross-platform; prebuilt single-file CLI binaries are published for Windows, Linux, and macOS. (The
  desktop app remains Windows-only for now.)

### Changed
- The desktop app's conversion step is slightly faster to start: it reuses the message total from the
  scan it just ran instead of counting every mailbox a second time before converting. Behaviour and
  progress reporting are otherwise unchanged. (Direct CLI users can do the same with a new
  `convert --expected-total <n>` flag.)

### Fixed
- **Inline images that are also real attachments stay visible.** A part that was both referenced inline
  (CID) and present as an explicit attachment was being hidden, so it could go missing from the
  attachment list. Such parts are now kept visible; purely-inline images remain hidden as before.
- **More accurate size/count estimates for forwarded-as-attachment messages.** The `scan` estimate no
  longer decodes the body of an embedded (`message/rfc822`) message just to measure it — improving both
  accuracy and scan memory use.
- **Cancelling a conversion no longer leaves a stray temp file.** Cancelling while an attachment was
  mid-flight could leak one temporary file; it is now disposed on cancel.

### Internal
- CI runs the desktop Rust unit and sidecar-integration tests (a Windows `cargo test` job), and builds +
  tests the engine on a Windows/Linux/macOS matrix (each leg also publishing the CLI single-file and
  smoke-running `scan`). Removed the unused Windows-only `System.ServiceProcess.ServiceController`
  dependency.

## [0.2.2] — 2026-06-28

### Changed
- Scanning is now **parallel and dramatically faster**. The dry-run that counts messages and estimates
  output size — the CLI `scan` step and the desktop app's pre-conversion scan — now parses each mailbox
  as several message-aligned byte ranges across CPU cores instead of one sequential pass. On a large
  multi-GB archive this is roughly **3–4× faster** (a 4.5 GB Gmail export scans in ~13 s instead of
  ~47 s), with no slowdown on a single very large folder. Peak memory during a scan is now **bounded and
  independent of mailbox or message size** (large messages spill to a temp file rather than residing in
  memory), so scanning a multi-GB archive no longer grows memory with the file. Scan results — counts,
  size estimates, dates, and warnings — are byte-for-byte identical to the previous sequential scan, and
  a scan-only parse never materialises attachment bytes or writes attachment temp files. (CLI scan JSON
  output and the GUI scan contract are unchanged.)

### Fixed
- The optional **"Import category colours"** step no longer hangs when the categories are already in
  Outlook. Re-importing colours that already existed in Outlook's master list left the brief background
  Outlook running and the import spinner stuck indefinitely. The importer now always shuts that temporary
  Outlook down (and finishes in a few seconds when there's nothing new to add), and the desktop app caps
  the step so it can't get stuck. No effect on the colours themselves.
- Thunderbird `.msf` reading no longer fails on a **reparsed folder**. A folder that Thunderbird had
  reparsed left a table-rebuild fragment in its `.msf` that the reader mistook for a second message
  table, so it gave up on that folder's metadata ("found 2 msgs tables") and fell back to mbox flags.
  The reader now recognises the rebuild marker and folds it into the real table, so tags, read/unread,
  and flags come across for those folders too. Affected only metadata fidelity — message content and
  folder structure were never at risk.

## [0.2.1] — 2026-06-27

### Added
- Thunderbird `.msf` enrichment now preserves **message priority** set inside Thunderbird. A
  priority a user or filter applied in Thunderbird is stored only in the `.msf` (not in the mbox
  headers), so it was previously lost; it is now read and written to Outlook's importance. Priority
  that arrived on the message's own `X-Priority`/`Importance` header was already preserved.
- Thunderbird `.msf` enrichment now drops **uncompacted dead copies**. An un-compacted Thunderbird
  folder can still hold old physical copies of messages it no longer shows; the converter now reads
  each `.msf` row's live mbox byte offset (`storeToken`, falling back to `msgOffset`) and exports
  only the messages Thunderbird still lists, so the PST matches the folder you see. Filtering
  activates only when every live row maps to a real mbox message boundary — on any uncertainty it
  keeps every message, so unique mail is never dropped.

### Changed
- Writer: large attachments (≥ 16 MB) are now written by streaming. A single large attachment
  previously caused writer-side peak memory to spike to a multiple of its size — the vendored
  layer materialised the full payload in memory while building the data blocks. The attachment
  data is now fed through a batched, bounded-residency pipeline, so the **writer-side** contribution
  to peak memory stays bounded regardless of attachment size (verified end-to-end: resident block
  count stays flat from 9 MB to 512 MB attachments). Small and medium attachments (< 16 MB) keep the
  existing `byte[]` path; output is byte-identical and is structure-validated by the independent
  MS-PST reader (`tools/pst-validate`). Note: the mbox parser still materialises one message at a
  time, so total process memory for a single multi-GB attachment remains parser-bound — removing
  that end-to-end ceiling is separate, future work.
- Writer: PST files are now built from scratch via `PSTFile.CreateEmptyStore()` instead of
  copying a pre-seeded blank seed file. The blank-seed asset, the seed-extraction helper,
  and the dev-only seed-regeneration tool have been retired; `PstWriter`, `PstPartManager`,
  and `ConversionRunner` no longer accept or require a seed file path.
- Writer: large folders convert dramatically faster. Adding a message was effectively
  O(n²) in the folder's message count — the vendored heap allocator located free space with
  a linear block scan that grew as a folder filled — so very large single folders slowed down
  progressively. The allocator now uses a maintained best-fit free-space index, keeping
  per-message cost flat. A ~16,000-message folder that took ~70 s now takes ~40 s; output
  validity is unchanged (verified against an independent MS-PST reader).
- Thunderbird enrichment is far quieter on real profiles. Two harmless internal conditions no
  longer raise per-folder warnings: (1) an **empty folder** (whose `.msf` has no message table) is
  now treated as "no messages" instead of an unreadable-`.msf` warning; (2) the dead-copy
  **live-offset filter declining to run** — the common, expected case for IMAP accounts, whose `.msf`
  rows usually carry no usable byte offset — is now silent. In both cases behaviour is unchanged
  (every message is still exported and flags/tags still applied); only the noise is gone. A genuinely
  corrupt `.msf`, and an ambiguous multi-table `.msf`, still warn. The aggregate filter-disabled count
  remains in the conversion report for diagnostics.

### Fixed
- Writer: a failed split (e.g. the next part can't be created mid-conversion) no longer
  deletes the already-completed previous part or leaves a stray blank part behind; the
  failure still surfaces as fatal, but completed output is preserved.
- Writer: a message carrying an attachment larger than a PST attachment can store
  (PidTagAttachSize is a 32-bit value) is now skipped and reported instead of writing a
  wrapped size or risking an out-of-memory load of the whole attachment.
- Desktop: the per-run temp config file is now removed if the conversion engine fails to
  launch (sidecar missing or spawn error), instead of being left behind in the temp directory.

## [0.2.0] — 2026-06-23

**Major feature enrichments — and a hard-won grudge against Mozilla Mork — ship with 0.2.0. The
headline is Thunderbird profile conversion.**

ContinuMail Converter now reads Thunderbird's `.msf` / **Mork** metadata. Point it at a profile and
your full folder and subfolder tree comes across — and the per-message state the mbox alone throws
away (**read/unread, stars, replied/forwarded flags, junk, and tags**) is translated into native
**MAPI properties (PID tags)** and shows up natively in Outlook. Tags become Outlook **categories**
under your real Thunderbird tag names. It's paired with a **scan-for-profiles** step that
automatically matches every mail account and local archive with its `.msf` sidecar — no hunting for
files. This resolves the v0.1.2 "Thunderbird flags/starred not preserved" and "tags unsupported"
limitations for live-profile conversions.

### New in 0.2.0 (CLI + GUI)
- **Thunderbird `.msf` / Mork enrichment** — read/unread, replied, forwarded, starred (→ follow-up
  flag), junk, and tags, recovered from a live profile and written as native MAPI properties.
  Degrades gracefully: an unreadable or mismatched `.msf` is skipped per-source and reported, never
  fatal.
- **Tags → Outlook categories** using your real tag display-names from `prefs.js` (non-ASCII included).
- **Scan for profiles** — auto-discovers Thunderbird profiles and pairs every mail account and local
  archive with its `.msf` sidecar; per-account detection (email / host) included.
- **Multi-account → one PST per account** by default (each account a top-level folder), with a
  "Combine into a single PST" toggle.
- **Junk handling** — leave / tag as a "Junk" category / move to a Junk Email folder.
- **Drop expunged messages** — optionally skip mail Thunderbird marked deleted but hasn't compacted
  out yet.
- **Outlook category colours** — `import-colours` (CLI) and a one-click card on the Done screen (GUI)
  push your Thunderbird tag colours into Outlook so the categories match.

**On category colours and COM:** category *assignments* live in the PST as MAPI properties (PID tags)
and need no Outlook. The **Master Category List** — the names-and-colours registry Outlook draws from
— does **not** live in the PST and can't be written from PID tags, so colour import drives Outlook
over COM to edit the CategoryList FAI message atomically (Windows only; Outlook installed and
**closed**). A `--plan-file` mode applies a previewed plan without re-scanning.

### Hardening, security & other changes
- **Mork reader — nested folders no longer read as empty.** Real `.msf` files reuse a small numeric
  table id across scopes; tables are now keyed by the composite (scope, id), so enrichment no longer
  silently finds zero messages on real profiles.
- **Mork reader — wider charset support** (windows-1252, Shift-JIS, Big5, EUC-JP, via the runtime
  code-page provider) and more robust column-dictionary detection.
- **`import-colours` fixes** — correct bytes for non-ASCII categories (e.g. "ÆØÅ"); only shuts down an
  Outlook instance it actually started; excludes the `NonJunk` pseudo-tag from candidates.
- **More mbox `X-Mozilla-Status` flags even without a profile** — replied / forwarded / starred added
  to read/unread (POP / older Local Folders stores; no effect on flag-less IMAP/EWS exports) (#7).
- **Faster large-folder writes** — per-folder `SaveChanges` is batched at checkpoints instead of after
  every message. No behaviour change.
- **GUI polish** — real source count on the Scanning screen (was "0 files"); one box per account on
  the Source step (was "first@x +N more"); full-height rail with no sideways scroll; multi-account
  defaults to split; stepper Back-navigation reaches the Accounts step.
- **Security** — the vendored multi-string deserializer validates its item count with unsigned
  arithmetic against the buffer length before casting, turning a malformed/oversized count into a
  clean `InvalidDataException` instead of `OverflowException`/`OutOfMemoryException`.

### Known limitations
- **`.msf` enrichment needs a live profile** (the mbox plus its sibling `.msf`). A bare exported
  `.mbox` still imports as before — only inline `X-Mozilla-Status` flags are recoverable, not
  tags / junk / expunged state.
- **`import-colours` is Windows-only and needs Outlook installed and closed.** Conversion itself still
  requires no Outlook — only tag *colours* do.

### Internal
- New from-scratch, read-only **Mork (`.msf`) reader** (`src/Mail2Pst.Core/Mork/`) with enrichment
  built on top (`src/Mail2Pst.Core/Msf/`); extensive unit + env-gated real-corpus tests.
- Pure, COM-free, unit-tested category-colour XML/stream helpers extracted from the colour-import path.
- Desktop helper extractions (account grouping, PST-name sanitization/de-dup, output-path join,
  discovery parsing) and the single public-primary repo migration with a `leak-check` safety net.

## [0.1.2] — 2026-06-18

A feature + hardening release. The headline is **Thunderbird subfolder (`.sbd`) support** — a new
CLI `discover` command that reconstructs a nested folder tree from a Thunderbird mail directory and
converts it to nested PST folders. **This is currently CLI-only; the desktop app does not yet expose
it.** The rest of the release is correctness, security, and robustness work that benefits everyone,
desktop users included.

### Added
- **Thunderbird `.sbd` nested-folder support (CLI).** A new `discover` command walks a mail-files
  directory (e.g. a Thunderbird "Local Folders" or account directory), reconstructs the nested tree
  from Thunderbird's `<name>` + sibling `<name>.sbd/` layout, and emits a JSON source list with an
  explicit nested `targetFolderPath` per source. Feeding that into `convert` produces a PST with the
  folder hierarchy preserved. A plain directory of `.mbox` files still works as before.
- **Nested folder paths in config.** `convert` sources accept a `targetFolderPath` array (e.g.
  `["Inbox","Archive","2026"]`) to place mail into nested PST folders; the engine creates the full
  path on demand. The existing `targetFolder` string remains single-segment shorthand.
- **`schemaVersion` on every CLI JSON event** so consumers can detect contract changes; the desktop
  app checks it permissively.

### Changed
- **CLI project/binary renamed `mbox2pst` → `mail2pst`** (sidecar `mail2pst-cli`). The product name
  (ContinuMail Converter) is unchanged; this only affects anyone invoking the CLI by its old name.
- **PST size-splitting is now predictive** — a part splits *before* a message would cross the cap,
  rather than only at a periodic checkpoint (which could overshoot a small custom cap).
- **Desktop app now uses a restrictive, local-only Content-Security-Policy** (previously unset).

### Fixed
- **NDR/bounce phantom attachment (KB-001).** Bounce notifications no longer surface a phantom
  embedded-message attachment in Outlook, regardless of how deeply the `multipart/report` is nested.
- **Stricter, cross-platform output-name validation** — reserved names, trailing space/period, and
  platform-invalid characters are rejected up front (#17).
- **Envelope-postmark validation** — the `From ` boundary validates the day-of-week and month, so a
  body line that merely looks like a postmark can't cause a mis-split (#2).
- **More accurate (component-aware) split-cap size estimate**, so very large messages split correctly (#4).
- A permission-denied source is **skipped and reported** instead of crashing the run; an empty sender
  address no longer fails a write; a config/output-dir setup failure emits a fatal JSON error instead
  of a bare crash; the mbox parse enumerator is disposed promptly on early exit.

### Known limitations
- **Thunderbird read/unread & starred state is not preserved.** Thunderbird stores per-message flag
  state in its `.msf` index, not the mbox, so an mbox-based conversion cannot recover it (messages
  generally import as read & unflagged). Read/unread *is* preserved for archives whose mbox carries
  real `X-Mozilla-Status` flags. (KB-002.)

### Internal
- New format-agnostic **round-trip integration test harness** (parse → write → PST read-back →
  compare), **CI** on every push/PR, and **Dependabot**. The PST writer and MIME mapping were
  decomposed for maintainability. No behaviour change.

## [0.1.1] — 2026-06-16

A post-launch correctness and robustness release. The headline is a **data-loss fix**:
some mbox files could silently merge messages. Upgrading is recommended.

### Fixed
- **Silent message loss on mbox files without blank separators.** A message boundary was
  previously only detected after a blank line, so two messages joined without one were merged
  into a single message — losing the second. Boundary detection now also recognizes the
  envelope ("From ") postmark line by its asctime shape. Validated against a real corpus of
  45,000+ messages with zero over-splitting.
- **Body corruption on mboxrd archives (e.g. Gmail Takeout).** Body lines beginning with
  `From ` are stored escaped as `>From `; these are now un-escaped so message text round-trips
  exactly.
- **Desktop app could hang at the end of a conversion.** The terminal `done` event could be
  dropped when the engine exited quickly; the convert output is now buffered with an exit
  fallback so the UI always finishes.

### Changed
- **Write failures are no longer silently skipped.** A PST write error — an engine bug, a
  vendored-library failure, or invalid internal state — is now **fatal**: the converter stops
  and reports it instead of producing a quietly-incomplete PST. A failed run deletes its
  in-progress PST part rather than leaving a half-written file that looks usable. (Malformed
  *input* is still skipped/warned, as before.)
- **Folder names are now validated by the engine,** not only the desktop UI — a hand-written
  config or direct CLI use can no longer place an unsafe folder name into the PST.
- **PST size-splitting no longer overshoots the cap.** When an output PST is split by size, the
  writer now splits *predictively* — before a message would cross the configured maximum — rather
  than only checking at a periodic interval (which could overshoot a small custom split size by up
  to ~500 messages).
- **Review screen:** sort the folder list by clicking column headers (▲/▼ for direction); a note
  on the Options screen clarifies that renaming sets a folder's name, not Outlook's display order.
- Documentation now describes large-attachment spill-to-disk accurately as bounding *queued*
  memory rather than implying full end-to-end streaming.

### Security
- **Upgraded MimeKit 4.9.0 → 4.17.0,** clearing the moderate `GHSA-g7hc-96xr-gvvx` (`NU1902`)
  advisory.
- **Added a restrictive Content-Security-Policy to the desktop app** (previously unset): it is
  limited to its own bundled assets and local IPC — no external network origins.

### Unchanged
- The CLI JSON Lines event contract (`scan` / `convert` / `version`) is unchanged.

## [0.1.0] — 2026-06-16

Initial public release. Convert mbox mail archives into Outlook PST files **without Outlook or
any Microsoft library installed** — a CLI engine plus a desktop GUI (Windows).

- mbox input (eml/msg deferred to a later release).
- Mirror (one folder per source file) or flatten folder mapping; size-based PST splitting.
- Metadata fidelity: To/Cc/Bcc, read/unread, importance, Message-ID/threading, HTML + plain-text
  bodies, attachments (inline CID handled).
- Free and open source (GPL-3.0-or-later); bundles the LGPLv3 PSTFileFormat reader/writer.
