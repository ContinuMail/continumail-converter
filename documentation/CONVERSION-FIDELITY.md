# Conversion fidelity between Thunderbird and Outlook

## Saved searches

Thunderbird search definitions live in hidden associated messages in the PST. The converter reads the profile list and folder indexes. An unreadable definition or an unmatched list entry makes conversion incomplete (`saved-search-not-converted`). Explicit exclusion is recorded as `saved-searches-excluded`.

A single PST can also contain Outlook search folders for combinations of supported read, flagged, replied, priority and tag conditions, and of text in the subject or the author (see below). They are made only where Outlook finds the same mail as Thunderbird. The other searches keep their definition only (`saved-search-kept`): text for which one mail gives no certain answer, text in the message, the recipients or other headers, dates, ages, sizes, attachments, junk states, online searches, two searches with one name, tags that share a name, and searches over folders with deleted mail that was kept, mail without a read state, or a priority that Thunderbird does not read. The same holds for split files, and when junk was moved (`saved-search-junk-moved`). Tags and priorities were compared in Outlook 16 and Thunderbird 162.

**Text in searches.** Outlook 16, Thunderbird 162 and Thunderbird 153.9 found the same mail for ASCII text, but each treats accented, full-width and other special letters in its own way. The converter therefore looks at every mail in the folders of the search. It makes the Outlook search only when the text is ASCII, at most 200 characters without quotation marks or backslashes, and each mail gives a certain answer: either the text stands in the field in ASCII, or it could not be found there whatever the characters outside ASCII stood for. A field that goes over several lines must give the same answer whatever becomes of the tabs and spaces at the start of a line. One mail with another answer is enough to keep only the definition. For "contains" and "doesn't contain" this means that every subject or author with a letter outside ASCII must also have the text itself. The supported conditions are "contains", "doesn't contain", "is", "isn't" and "begins with" for the subject and for the author, in a search with at most 32 different texts.

A mail also gives no certain answer when the programs may see different values: a subject with a space at its end or a tab; "Re:" more than once, or another short word with a colon in front, when the text depends on it; text at the beginning of the rest behind such a word; a text that is found only behind the first 200 characters; an encrypted mail, whose real subject Thunderbird stores once the mail was read; a missing or doubled field; damaged encoded words; and an author field with several people or in an unusual form. The answer is about the mail at the time of the conversion. Mail that is added to those folders later can be found by one program and not by the other.

The bytes of these conditions are those with which Outlook gave the recorded results (`tools/fidelity/text_hits.json`). "Doesn't contain" and "isn't" for an author, a subject behind "Re:" with "begins with", and fields that are missing were not measured in Outlook. The first is the opposite of a measured condition; for the other two no Outlook search is made, except that a mail without a subject counts as one with an empty subject.

A search that needs a folder or tag that is not in the PST cannot be restored by an export (`saved-search-not-restorable`). The conversion is incomplete then. The hidden records contain search terms and account details. Clean copies remove those records and retain native Outlook searches.

Export writes an empty placeholder and a Thunderbird index with criteria and addresses for the exported account. It follows folder IDs and current Outlook definitions. Deleted native searches stay deleted. Unsupported edits or unavailable scope are reported as `saved-search-changed`. Outlook searches without a matching record must translate independently or the export reports `outlook-search-not-exported`. Both outcomes are incomplete. One damaged record is reported and does not stop the export.

## Outlook PST to Thunderbird MBOX

ContinuMail exports mail from Unicode PST files since v0.4.0. It reconstructs MIME from MAPI properties and available transport headers. The Windows app and CLI use the same exporter.

The classes are explained [below](#classes).

| PST data | Thunderbird output | Class | Limits |
| --- | --- | --- | --- |
| Mail folders | A small Thunderbird profile with one account: one mbox per folder with nested `.sbd` directories, and an index for every folder whose file has another name | Limited. Partial below about 20 levels | Import it with Tools > Import in Thunderbird. Every folder keeps its exact name, also `C#`, `Q1/Q2`, `CON`, very long names and two folders with one name. Thunderbird shows the name of the file until the folder has been opened once (`folder-name-after-opening`). The names stay after a restart, Repair Folder and Compact, and come back on conversion to Outlook. If an index is lost, or Thunderbird has made it again without the name, the name comes from `.continumail-folders.json`, but only for a folder that still begins with the same mail. Otherwise the name of the file is used, and the report says so. That file has the names of folders, so treat it as you treat the mail. Empty folders are kept. If you leave them out, a notice counts them (`empty-folders-omitted`). Each selected folder retains its own copies. Names of files are shortened so that the folders fit in a normal profile folder. That gives about 20 levels. A folder that lies deeper keeps its name and its mail, but is put beside the folder it was in, and the export is incomplete (`folder-path-too-long`). On conversion back to Outlook it goes into that folder again, unless you moved it. Mail at the top of the PST, outside all folders, goes to a folder `Root Mail` (`folder-renamed`), and back to the top on conversion to Outlook as long as that folder still begins with the same mail. The top folder is the one that the PST names. A folder with items that no way leads to from there, such as one that damage took out of the list of its parent, comes along beside the others (`folder-outside-outlook`) |
| Read state and last action | Read, replied and forwarded bits in `X-Mozilla-Status` | Verified | Outlook keeps the last action only. Mail that this converter marked as both replied and forwarded keeps both. |
| Follow-up flag | The marked bit, which is a star. A flag with dates, a reminder, a colour, a text or its own title, a finished one, and a reminder without a flag, is also a task in `Outlook follow-up.ics` with a link to the mail | Limited. The star is verified | Thunderbird stores one mark per mail, so it does not show the dates with the mail, and not the colour at all. Importing the file is a choice of its own. Each one is reported (`follow-up-omitted`). The flag of an attached mail is in no list of tasks. It is in a sealed field of that mail (`X-ContinuMail-Outlook-Values`), is reported as not shown (`attached-state-not-shown`), and comes back as it was unless the star of the attached mail was changed. A mail without a Message-ID, or with one that another mail also has, gets no link. Reminders that Thunderbird will not show are reported (`reminder-not-shown`). The time of one that has passed, or comes within a day, stands in the task. One that comes later would be missed, so it holds the result back. On conversion back to Outlook the task becomes the flag of its mail again, with what the user changed in the calendar. A time of day is kept beside the flag, where Outlook does not show it (`follow-up-time-omitted`), and the next export has it again. |
| Categories | A tag of its own for every name, with the name and colour in the settings of the exported profile | Limited | Thunderbird adds the tags on import and leaves the tags of the user as they are. If the user already has one of these tags with another colour, that colour stays. Thunderbird can show a tag without a colour but does not import it, so a category without one is shown in a grey (`#7D7d7F`, in exactly these letters) that is not a colour on the way back. A grey that you choose yourself is one. It is reported (`tag-without-colour`). A category `Important` gets its own tag beside the one of Thunderbird, because the user can have renamed that. The key in the mail alone gives the name back, also when the mail was moved. |
| Internet headers | All stored headers in their original order, also a line among them that is no field | Verified | A line that is no field in front of all others comes back too, but not in an attached mail: there it is left out and reported (`transport-headers-omitted`). People in BCC, MIME structure and `X-Mozilla-*` state are never taken from stored headers. The name of a group in BCC is, when the people are the same in the PST. If a stored header disagrees with the PST, the PST wins. |
| Importance and sensitivity | `Importance`, `X-Priority` and `Sensitivity` | Verified | Nothing is written for normal importance. |
| Read receipt request, expiry and draft state | `Disposition-Notification-To`, `Expires` and `X-Mozilla-Draft-Info` | Verified. Unverified for the requests of a draft | Stored headers with the same meaning are kept as they are. Without a state in the PST a receipt request is kept and reported. A draft has its requests for a read receipt and a delivery receipt in the draft settings, where Thunderbird looks for them. |
| Sender and recipients | From, Sender, To, CC, BCC and Reply-To | Verified. Partial for people that the PST has no address for | Exchange can name people by their place in its directory. Their internet address is taken from their own entry or search key, or from another mail, a contact or an attached mail in the same PST with the same directory name. If the PST does not have it, the person is exported with the name alone (`Name <>`): Thunderbird shows the name and leaves the person out of a reply to all, and the report says so (`address-not-in-source`). The same happens when the PST has two addresses for one person (`address-conflict`) or something could not be read (`address-reconstruction-failed`), and then the output is withheld. Stored internet headers and people with the same name are never used for this. If a stored author or sender disagrees with the PST, the PST is used and the output is withheld. |
| Recipient who is neither To, Cc nor Bcc | The field `X-Outlook-Other-Recipient` with the number from the PST | Limited | Outlook does not write such recipients. Thunderbird shows the field only in the source of the mail. Reported (`recipient-type-unsupported`), and the export is incomplete. |
| Submission and delivery times | Date, Received and Delivery-Date | Verified | A distinct MAPI delivery time can supply Delivery-Date when transport timestamps are unavailable. |
| Conversation identifiers | Message-ID, In-Reply-To and References | Verified | Thread grouping depends on the client and available IDs. |
| Message body and files | Plain text, HTML, attachments and inline resources. Mail from this converter comes back byte for byte, unless its content was edited in Outlook. The lines in which a mailbox keeps its state (`X-Mozilla-*`) and `X-ContinuMail-Outlook-Values` are not part of the mail: they are written anew by each export. After an edit the edited mail counts, and the text and files that were not edited keep their places, descriptions and dates. What was known about an edited one is given up and reported (`stored-value-unverified`) | Verified for plain text, HTML and files. Partial for RTF, objects, and items attached to a mail | Outlook's own format (RTF) becomes HTML: letters, colours, fonts, alignment, lists, links, tables and pictures. A stored plain text stays beside it. Anything in the RTF that HTML or the converter cannot show is reported. Objects of other programs, such as charts, are shown as in Outlook (when converting on Windows) and kept as files. Word, Excel and PowerPoint documents become ordinary documents. Excel marks a workbook in a mail as hidden, so choose View > Unhide after opening it (`workbook-window-hidden`). A file inside the text shows its icon and name at its place, and is opened from the list of attachments. On the way back to Outlook an unchanged mail gets its RTF, icons and objects again. The exported mail holds them in a part that mail programs do not show, together with what the objects say about themselves, such as the path a file came from. They are sealed with a key in `.continumail-original.json` beside the mailboxes, because anybody can send a mail that looks like one of ours. Without that file, or when anything in the mail was changed, the converted mail is used and the report says so (`original-format-not-used`). A mail that is attached to another one, one with a file that could not be exported and one that is too large keep no original; the last two are reported (`original-format-omitted`). When a mail holds plain text, HTML and RTF that differ, the text that Outlook shows is used, and all of them go back to Outlook (`rtf-out-of-date`). A contact, appointment or task that is attached to a mail becomes a `.vcf` or `.ics` file on that mail, with the values that such an item has in an exported folder. Of a note, a contact group or another kind of item only the title, text and files are kept (`embedded-item-partial`), and you may keep the result. Attached emails are kept with their read state, star, replied and forwarded mark and categories. Thunderbird does not show these. When such a mail is copied to a folder, it gets its tags and its replied and forwarded mark. Thunderbird marks the copy as read and without a star, as it does with its own saved mail, until Repair Folder is used. The report says so (`attached-state-not-shown`). Attached contacts, appointments and tasks keep only their title, text and attachments. A damaged attachment is left out with a warning. The dates on which a file was made and changed go both ways (`creation-date` and `modification-date`, RFC 2183), to the second. Outlook 16 notes them only for a file that somebody attached from a disk, and there they are those of the file. Another program or a server can have noted the moment at which it stored the file. Nothing in the PST tells the two apart, so what the PST says is exported. A mail in a damaged PST that lost its list of attachments or recipients is exported without them and reported (`attachment-list-missing`, `recipient-list-missing`) |
| Values that only Outlook has a place for | The header field `X-ContinuMail-Outlook-Values`. Thunderbird does not show it | Limited | Voting buttons, the answer to a vote, companies, contacts, billing information, mileage, fields of your own, a time before which the mail is not sent, a request for an answer (Outlook sets it with voting buttons), and a request for a delivery receipt on a mail that is not a draft. An import puts them back as they were. They count only for the very mail that they were exported with, and only when `.continumail-original.json` of the export is still with the mailboxes. A mail that you edit, or send on as a new one, does not get them (`outlook-values-not-used`). The field then stays as text among the internet headers. A mail that you attach to another one keeps its own. Tags, the star and the read mark change nothing. **The field is readable for everybody who gets the mail file**, for example when you forward the mail as an attachment, and fields of your own can be internal. Not exported, and reported by kind (`outlook-values-omitted`, the export is then incomplete): the link from a mail to an entry in the contacts, more than 256 KB of values in one mail, a field that has a name of this converter or a form that Outlook does not offer, a list of fields that is damaged, and all of them when the PST has no key of its own. |
| Links to files outside the mail | The name and address in Thunderbird's own form for a detached file. Nothing is fetched. `--detached-files-from <folder>` puts files that you detached into that folder back into their mail on the way to Outlook | Partial | Thunderbird opens links to files on a disk, as long as the file is there. It opens files on a server only when the setting `mail.allowed_attachment_hostnames` has that server, and shows web links, such as OneDrive files, as not found. Both are reported (`attachment-link-not-openable`). The name and the address, which are all that the PST has, are in the mail. |

The exporter also writes `X-Mozilla-Status2` with a zero value. Thunderbird generates its own folder indexes from the mailboxes. ContinuMail writes a small index (`.msf`) only for a folder whose file has another name and for a saved search. It does not modify a running profile.

Contacts, calendars and tasks are exported as address books and calendar files of the exported profile ([calendars](#calendar-export)). Every item counts by its own kind, whatever the folder is for. Notes and journal entries have no place in Thunderbird. They are counted (`notes-left-out`), and the export is then not complete. The user can keep it if nothing else is missing. Items of an unknown kind are reported (`non-mail-folder-excluded` or `item-class-unsupported`) and hold the export back. If you select only some of the folders, that report is only a notice.

<a id="calendar-export"></a>
**Calendars and tasks as iCalendar files.** Everything here was compared with the PST by a second program. Times, series, changed dates and reminders were also read in Thunderbird 162.0 and ESR 153.9.0: 446 made-up items around the clock changes of 2027 in each of three time zones, at once and after one and two restarts. So were the people of a meeting with their role and answer, and the state of appointments and tasks.

| PST data | Calendar file | Class | Limits |
| --- | --- | --- | --- |
| An event or task that came from Thunderbird | The lines that it had, with its ID, times, zone names, rule and reminders. Items that the import divided are one again | Verified for times, titles and own fields | After a change in Outlook the values of Outlook count. If one of several parts was changed, each part is an event of its own (`calendar-event-apart`). Dates of a [task of another time zone](#a-repeated-task-of-another-time-zone) that were ticked off in Outlook are finished dates of the one task |
| A repeated task whose pattern leaves dates out or has moved dates | `EXDATE` for a date that is left out and `RDATE` for a moved one. When the task is on a moved date, the rule starts on the day that this date stands for, which is left out | Unverified in Thunderbird | A moved date with a time of the day, before the pattern, or in a pattern without an end: only the current date (`calendar-series-unreadable`) |
| Appointments, whole days, meetings, answers | `VEVENT` with the time, zone, place, text, people, answers and state | Verified | "Out of office", "working elsewhere" and "personal" are no values of Thunderbird. They are kept in the file and counted (`calendar-value-kept`) Your own answer to an invitation is shown at your name when the PST makes clear who you are: at least three mails, 95% of them received by one address, no own meeting with another organizer, and that address once among the guests. Otherwise the report says that the answer is only kept in the file |
| Series with changed and deleted dates | One rule, `EXDATE`, and a whole event for each changed date | Verified | Only the first date is exported when the pattern is damaged (`calendar-series-unreadable`) or no zone in the file can have its clock (`calendar-series-zone`). A changed date whose own item is missing in the PST has what the pattern says of it (`calendar-item-incomplete`). One that nobody changed since the import goes back all the same, with the lines it had |
| Reminders | `VALARM`, with what was put off or is over | Verified | The default reminder of Outlook is 15 minutes in the file. Outlook counts minutes and Thunderbird the time on the clock. When the clock changes in between, the date is written as a changed date with the moment of its reminder. In a series every such date of the next 20 years has it, at least the next 40, and fewer when it has large files. Later ones differ by that hour (`calendar-reminder-clock`) |
| Text and files | Plain text with the formatted one beside it, files inside the calendar file | Partial | Thunderbird 162 and 153 show no files inside, a known limitation (`calendar-attachment-inside`). A picture in the text is such a file too, also when Outlook has it inside its RTF. Text in RTF is converted and can look different (`calendar-text-converted`). When Outlook's own plain text does not prove that all the words are there, the output is withheld (`calendar-text-uncompared`). What ties it to the text is a parameter of its line (`X-CONTINUMAIL-PICTURE`), and an import puts it back in its place. Outlook 16 shows it there in an appointment. Of a task it shows the file in the list only (`task-picture-not-shown`). Thunderbird does not show it, a known limitation (`calendar-picture-hidden`). When the text shows a picture that has no file, or whose file was left out, the export is incomplete (`calendar-picture-omitted`). A picture that is taken out of the text in Thunderbird is an ordinary file in Outlook. Attached mails and items are left out (`calendar-attachment-omitted`) |
| Tasks | `VTODO` with days, state, percent, completion and reminder | Verified | "Waiting", "deferred", hours of work and the owner are kept in the file and counted. Of a task that comes again some days after it is finished, the current one is exported (`calendar-task-regenerates`). A time of day that another program gave a task is exported when the PST says which moment it is, and else kept in the file |
| Every other value | `X-CONTINUMAIL-VALUE` in the item, as it is. An import puts it back | Limited | Thunderbird does not show it. What can mean something to a person, such as an online meeting or a field of your own, is counted by kind as a known limitation (`calendar-value-kept`). What Outlook does not show either is one notice (`calendar-value-internal`). "No" and 0 are kept too, unless a document says that 0 is the same as nothing. A value of a form that cannot be written is missing, and the export is incomplete (`calendar-value-omitted`) |

### Contacts to a Thunderbird address book

`python tools/fidelity/contacts_back.py` compares the address books with the PST. Its random contacts also hold what Outlook 16 stored in a PST that it made itself.

| In the PST | In the address book | Status | Notes |
|---|---|---|---|
| Name, nickname, company, department, job title, profession, notes as text | The same fields | Verified | A character that no text can have, such as NUL, is left out of the shown text and kept beside it |
| Three e-mail addresses | E-mail addresses in their order | Verified | An Exchange name is replaced by its SMTP address when the PST has it, and is otherwise reported (`contact-address-unresolved`). A name of an address that is not the name of the contact is kept, but not shown |
| All phone numbers | Phone numbers of the same kind | Verified | Assistant, callback, radio, primary and telex have the kinds `x-assistant`, `x-callback`, `x-radio`, `x-primary` and `x-telex` |
| Business, home and other address | Work and home address, and one without a kind | Verified | Which one is for letters is kept, but not shown |
| Office | The second part of the work address | Limited | Thunderbird shows it below the street, without a name. When somebody edits the card there, the form puts it into the street. The import takes it out again while the street is the same |
| Web page, personal web page, FTP site | Web pages | Limited | Thunderbird shows only whole addresses. One without `http://` is in the card and in the form, and is reported (`contact-values-not-shown`). An FTP site without `ftp://` is only kept |
| Birthday, anniversary | The day | Limited | When only a moment is stored and it can be one of two days, it is reported (`contact-day-unclear`) |
| Photo | Photo | Verified | A format that Thunderbird may not show is reported (`contact-photo-unknown`) |
| Categories, spouse, children, manager, assistant, hobbies, gender, language, certificate, free/busy address, reading of the name | A line of the card | Limited | Thunderbird keeps them and does not show them, so they are lines of the note too. A certificate is not (`contact-values-not-shown`) |
| Private, file as, flag, reminder, formatted notes, fields of your own, and every other value | `X-CONTINUMAIL-VALUE` in the card, as it is | Partial | What a person can read is a line of the note too (next row). The rest is not shown. What can mean something to a person is counted by kind as a known limitation (`contact-values-kept`). What Outlook does not show either, such as its internal numbers, is one notice (`contact-values-internal`). Both are kept, so neither makes the export incomplete |
| Values without a place, as text | Lines at the end of the note, such as "Customer ID: 1234" | Limited | On by default, `--no-contact-values-in-notes` leaves them out. The note of the user stays above them, and nothing that it says already is added. Exchange addresses, internal numbers, binary values and values of programs get no line. The way back takes unchanged lines out, so the note is exact. A moved line stays as text. A line that was changed or deleted is the word of the user: its old value is not used (`contact-values-outdated`). A field of your own is said as Outlook shows it: "No" and 0 too, 25% for a percent field (stored as 0.25) and "90 minutes" for a duration. An empty one gets no line. Times of a reminder are those of the clock of the computer that made the export, with the difference to UTC. A group gets no lines, because Thunderbird finds a list by its description. A contact that was imported from Thunderbird before gets lines only for what Thunderbird has no place for in the card (`contact-values-in-notes`) |
| What Outlook writes by itself, such as its version, an unknown sender, or the start of the notes again | `X-CONTINUMAIL-VALUE` in the card, as it is | Verified | Not counted, but only while the value says nothing more than the card does. With anything else in the same place it is counted |
| Attached file | `X-CONTINUMAIL-FILE` in the card, up to 128 MB for each contact | Partial | Not shown (`contact-values-kept`). Thunderbird 162 and ESR 153.9 open, edit and save such a contact and keep the file as it is, but saving one with 64 MB or more takes several seconds and up to 2 GB of memory. What is more than that is left out, and so is a link, an item or an object (`contact-file-omitted`) |
| "File as" of a contact with only a phone number or a note | Beside the card | Limited | Outlook lists the contact by it. Thunderbird needs a name, a company or an e-mail address, and otherwise shows an empty line. No name is made up, and it is reported (`contact-values-not-shown`) |
| Contact group | List | Limited | A member that is no contact of the folder gets a card (`group-member-own-card`). So does one whose first address in Outlook is not one that Thunderbird can write to, because the list would write to the second one. A group in a group stays linked: Thunderbird takes a member for a list when its card has the name of the list and, as the address, its description or else the name again. So the export adds one such card for each inner group (`group-link-card`), which the address book shows as one more line. The inner group must keep its name and its description in Thunderbird, or mail to the outer list goes to an address that does not exist. When the inner group is not exported, or when a card cannot link it, it is replaced by its members (`group-in-group`). The notes of a group become the description of the list. When you pick a list in the To field, Thunderbird reads its name and description as an e-mail address, and with some texts it would send the mail to an address that does not exist. Such texts are changed as little as possible, and all others stay exactly as they are. In the notes (`group-notes-changed`) several lines become one, with a comma between them when the next line starts with a capital letter or a digit, or a full stop after an empty line. `;` becomes `,`, and `<` and `>` become `(` and `)`. Tabs, unusual blanks and several blanks become one blank, and invisible characters go. `"` becomes `'`, and `@` becomes " at ", only where Thunderbird cannot read them: an address at the start stays, one in a sentence does not. In the name (`group-name-changed`) the same is done, and `\` becomes `/`. Beside a description Thunderbird can read more names, so fewer change. Name and notes together can have about 800 characters, in every script (an emoji counts as two or more). Longer notes are cut at a word and end with "…" (`group-notes-cut`), and the name is cut only when it is too long by itself (`group-name-cut`): without notes that is 800 characters, or 400 when it has a mark such as a comma or a full stop. When Thunderbird would take a list for another one, or for a person with that name and address, it gets a number: "Team (2)" (`group-name-numbered`) |
| What came from Thunderbird | The same card with the same ID | Verified | A value that was changed in Outlook wins over what was noted about the old one (`contact-form-outdated`). The order of the lines and the way in which a value is written can differ |

**The way back.** When the address book is converted to a PST again, a contact or a group gets all of this back, also after Thunderbird saved the card from its form. `contacts_back.py` compares every property with the first PST. A change in Thunderbird wins: the values that depend on it are left out and named by kind (`contact-values-outdated`), and the others are used. A card in another address book, a card where name, e-mail addresses and phone numbers are all new, and a damaged line get nothing (`contact-values-not-used`). A card that only a list needed is no contact as long as it is unchanged and in a list. Of an attached file the name, kind, content and times come back. The card of a group in a group becomes the link again and no contact. What Thunderbird does with it now decides, whoever made the card: with members added to the inner list it stays linked, and when it no longer fits a list, its name and address stay a member of the outer group (`group-link-broken`). It is never a contact in Outlook, unless you put something into it, such as a note or the address of a person. When you delete the card or take it out of the outer list, the group no longer has the inner one in it, and the report says so (`group-link-removed`). A card of your own that Thunderbird takes for a list becomes a link too, and stays a contact. When the inner list goes to another PST file, or several address books have a list of that name, the members, or the name and address of the card, stand in its place (`group-link-lost`). A group in a group that the export replaced stays replaced. A name or description that the export changed for Thunderbird comes back as Outlook had it, also when it was cut. When you wrote another one in Thunderbird, yours is used.

A contact or a group that cannot be read is reported (`contact-unreadable`, `contact-group-unreadable`), and the others are still written.

## Thunderbird and MBOX to Outlook PST

The following tables describe conversion into PST. Thunderbird profile conversion reads Mork metadata from `.msf` indexes where available.

<a id="classes"></a>
**Classes.** Every row has one. A row that covers several cases has the lowest class that applies.

| Class | Meaning |
| --- | --- |
| `Verified` | Verified equivalent. It was compared with the source by a check of its own, and opened in the program that receives it |
| `Limited` | Preserved with a compatibility limitation. Everything is kept and comes back on the way back. The other program shows it in another way |
| `Partial` | Partially preserved. Something is lost or does not work |
| `Omitted` | Not converted |
| `Unverified` | Converted, but nobody has compared it with the source by a check of its own yet. Something may be missing |

A report that names a loss does not make the class better.

> **Mail flag/tag fidelity needs a Thunderbird _profile_.** Pointed at a full profile, the converter reads each folder's `.msf` index for authoritative read/unread, replied/forwarded, starred, junk and tag state. From a bare **mbox** file, those are recovered only where inline `X-Mozilla-Status` headers exist. Calendar, Contacts and Tasks always come from the profile's own stores.

<!--
  EDITING THIS FILE (hand-maintained — no generator is committed):
  * The tables are fenced box-drawing grids; every character INSIDE a box must be single-width.
    No emoji, CJK or other double-width glyphs in any cell — they wobble the borders.
  * The Status column has one of the five classes: Verified / Limited / Partial / Omitted / Unverified.
  * To edit: pad each cell to its column width, and redraw the ├─┼─┤ separators to match if a
    column widens. Columns align by character count. Keep it user-facing — no PR numbers,
    issue IDs or branch names anywhere in the doc.
-->

---

## ✉️ Mail

_Thunderbird messages → PST mail items_

**Status:** See the class of each row. The report of each run names what applies to your mail. The `.msf` index gives the read, flag and tag state when a profile is used.

```
┌─────────────────────────┬────────────────────────────┬──────────┬──────────────────────────────┬───────────────────────────────────────┐
│ Source field            │ Goes to                    │ Status   │ Notes / Why                  │ MAPI property                         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Subject                 │ Subject                    │ Verified │                              │ PidTagSubject                         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ From / To / Cc / Bcc    │ Author + recipients        │ Limited  │ Outlook shows one author     │ PidTagSentRepresentingEmailAddress    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Sender                  │ Sent on behalf of          │ Verified │                              │ PidTagSenderEmailAddress              │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Reply-To                │ Reply recipients           │ Verified │                              │ PidTagReplyRecipientEntries           │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Date sent / received    │ Sent & received time       │ Verified │ Unclear zone: see below      │ PidTagClientSubmitTime, DeliveryTime  │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ HTML body               │ HTML body                  │ Limited  │ Several parts: joined        │ PidTagHtml                            │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Plain-text body         │ Plain-text body            │ Verified │ None added to HTML mail      │ PidTagBody                            │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Attachments             │ Attachments                │ Verified │ Empty files are kept too     │ (attachment table)                    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Detached / linked files │ Link in the attachments    │ Partial  │ Only https opens in Outlook, │ PidTagAttachLongPathname              │
│                         │                            │          │ others: name and address     │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Pictures in the text    │ Pictures in the text       │ Partial  │ Two under one ID: see below  │ PidTagAttachFlags                     │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Message-ID / References │ Threading + conversation   │ Verified │                              │ PidTagInternetMessageId               │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Internet headers        │ Internet headers view      │ Limited  │ Without X-Mozilla-* lines    │ PidTagTransportMessageHeaders         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Read / unread           │ Read state                 │ Verified │ From .msf or headers         │ PidTagMessageFlags                    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Replied / forwarded     │ Reply / forward icons      │ Limited  │ Both: the reply icon shows   │ PidTagLastVerbExecuted                │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Flagged / starred       │ Follow-up flag             │ Limited  │ A star has no date, so it is │ PidTagFlagStatus                      │
│                         │                            │          │ not in the To-Do List        │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Tasks of an exported    │ Flag with dates, reminder, │ Partial  │ Shows days. A changed mail   │ PidLidTaskDueDate, PidLidReminderTime │
│ follow-up flag          │ text, title and colour     │          │ leaves an ordinary task. In  │                                       │
│                         │                            │          │ the To-Do List, see below    │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Importance / priority   │ Importance                 │ Limited  │ 5 levels show as 3           │ PidTagImportance                      │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Sensitivity             │ Sensitivity                │ Verified │                              │ PidTagSensitivity                     │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Receipt request, expiry │ Receipt request, expiry    │ Verified │                              │ PidTagReadReceiptRequested            │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Draft                   │ Unsent message             │ Verified │                              │ PidTagMessageFlags                    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Tags / labels           │ Categories                 │ Limited  │ Colours: see below           │ PidNameKeywords                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Junk status             │ Junk category / folder     │ Limited  │ Configurable                 │ PidNameKeywords / folder              │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Deleted, not compacted  │ Mail in its folder         │ Limited  │ Shown as ordinary mail       │ —                                     │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Folder structure        │ PST folder tree            │ Verified │ mirror or flatten            │ (folder hierarchy)                    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Recipient in the list   │ The same, by a view in     │ Limited  │ Sent, Drafts, Templates and  │ 0x6835, 0x683C, 0x36E0 (hidden item)  │
│ of outgoing mail        │ each such folder           │          │ Unsent Messages: see below   │                                       │
└─────────────────────────┴────────────────────────────┴──────────┴──────────────────────────────┴───────────────────────────────────────┘
```

**The recipient in the list of outgoing mail.** Thunderbird shows whom a mail went to in Sent, Drafts, Templates, Unsent Messages and the folders below them. Outlook shows the sender in a folder of an added PST, so every line had your own name. Each of these folders now has a view named "Compact with recipient". It is Outlook's own view Compact with "To" in place of "From", with the values that Outlook 16 stored for such a view. View > Change View gives any other view, and nothing else in the PST depends on it. Which folders are meant follows Thunderbird: what it noted for the folder (its list of folders, the index), the folders chosen in the account settings, and the fixed English names at the top of Local Folders and of POP accounts. A folder of an IMAP account that is only named "Sent" gets no view when neither the server nor the settings say what it is for, because Thunderbird shows the sender there too. A folder of the PST that gets other mail as well, or the junk of all folders, keeps Outlook's view. Without the profile only the index of a folder counts. The headings of the columns are in English. Columns that you chose yourself in Thunderbird are not carried over.

**Two pictures under one ID.** Outlook shows the first and Thunderbird the last. The PST has the last one first, so Outlook shows the same picture, and a mail that goes back to Thunderbird has its own order again. When links in one mail ask for different orders, the report names the mail (`inline-picture-not-shown`).

**Which files are part of the text.** Only a file that Outlook draws in the text is marked so. It must be a picture of a kind that Outlook draws, shown by `<img>` or as the background of the page. A file that is only linked or named, hidden, or the second one with an ID is not marked. Outlook also lists a marked file when its text does not show it, so the mark hides nothing.

**Dates that are not clear.** A time that cannot be read is never replaced by midnight: the date stays empty (`date-unreadable`). The names of zones in RFC 5322 count, and those with one meaning in the whole world, such as `CEST` and `JST`. For another name, such as `BST` or `IST`, or no zone at all, the hour is not certain and the report says so (`date-zone-uncertain`). `BST`, `AST` and `NST` are taken as British, Atlantic and Newfoundland time, as in Thunderbird, and the rest as UTC. For a time without a zone, and for many names, also `UTC` and `CEST`, Thunderbird shows the zone of the computer instead, so it can show another hour than Outlook. The field itself is kept in the internet headers.

**NUL and other control characters.** Programs read a text in a PST up to the first NUL. The import takes such characters out of all texts of a mail, and out of a subject the other control characters too. It notes their places, and the export puts them back into every text that was not changed (`control-characters-hidden`). Two receivers or two files whose texts differ only in such characters cannot be told apart, so there they stay out and the conversion is incomplete. A clean copy has the texts without them and without the note. A contact, a mailing list, an appointment or a task has its texts without the NUL too, and each such text once more in a field "Text with NUL characters", with `\0` for a NUL and `\\` for a backslash. An invitation or a receipt with a NUL in its details stays an ordinary mail with its file.

**Fields that a mail has twice.** The first `Date`, `Subject`, `Message-ID`, `References` or `In-Reply-To` counts. The export writes the others as well, unless the first was changed in Outlook. Then only the new value is written (`stored-value-unverified`).

**Priority.** The two outer levels show as high and low in Outlook. The exact level is kept in the PST and comes back. When the fields of a mail disagree, the level that Thunderbird shows decides: it reads `X-Priority` and `Priority`, and takes the last one. `Importance` and `X-MSMail-Priority` count when the mail has neither.

**Text of another kind.** Thunderbird shows a text such as `text/markdown` or `text/csv` in the mail. When a mail has no other text, Outlook shows it as plain text, with its marks: `text/enriched` is not formatted. It comes back with its own type and bytes, or as plain text when you edit it in Outlook. Beside plain or HTML text, or with a name of its own, it is a file in Outlook.

**Newsgroups.** The messages of a news account that are stored on this computer are converted like mail, in a folder with the name of the server. Thunderbird often keeps only the list of a newsgroup. The report then says how many messages are not here (`mail-not-on-this-computer`), but the result is not incomplete for that.

**Meeting mail.** An invitation, cancellation or answer for one meeting becomes a meeting item of Outlook, if its people are those of the mail and Outlook shows all it says. So does a whole series whose dates are one pattern of Outlook, and one date of a series. Dates of the series that have another time, title or place in the same text are in it. In a series of whole days such a date can have a time, if its zone has the rules of this computer. A length (`DURATION`) in place of an end is the end, unless the clock changes within it. When the clock changes within the first date of a series, Outlook and Thunderbird give the later dates another length. Such an invitation stays an ordinary mail, and an export has no dates for such a series of Outlook (`special-item-partial`). If such a date says anything else, or has no title or place while the series has one, the mail stays an ordinary one with its calendar file. What each guest answered before is beside the guest. Its time zone and reminder come along, and a whole day is that day on this computer. Outlook lets the reader answer only when the PST says who got the mail. That is an identity of the profile to whom the mail is addressed, or the address in `Delivered-To`. If neither is there, the buttons are off, and the report says `meeting-reader-unknown`. A description or a further guest is no obstacle when the mail itself shows them. Nor are six lines that a program writes for itself: `X-APPLE-CREATOR-IDENTITY`, `X-APPLE-CREATOR-TEAM-IDENTITY`, `X-ENTOURAGE_UUID`, `X-MOZ-GENERATION`, `X-MOZ-RECEIVED-DTSTAMP` and `X-MOZ-RECEIVED-SEQUENCE`. They say nothing about the meeting, Outlook does not show them, and the export writes them again. With any other line that Outlook has nothing for, the mail stays an ordinary one. Nothing is put in the calendar. The original calendar text comes back on export as long as Outlook says the same about the meeting. If it was changed in Outlook, the export writes the new values. So does a series, a whole day or one date of a series that an export of this converter wrote. Other meeting mail is partially preserved: it stays a mail with a calendar file, and the report says so.

**Meeting mail from Outlook.** The export makes the calendar text from what Outlook has: time, place, people, answer and ID. A room or another resource is `CUTYPE=RESOURCE` there and a blind copy of the mail, and comes back as a resource. Thunderbird shows the invitation. The time is exact and has the time zone of Outlook. An hour that the clock shows twice is written in UTC. A whole day is written as a day, if Outlook has the time zone in which it starts at midnight. One date of a series names the date it replaces. A whole series has its rule, the dates that are left out and those that are different, when all of that is certain. An answer that suggests another time names both times. If something about the dates is not certain, there is only the text, and the report says `special-item-partial`. All else that Outlook has about the meeting and the calendar text cannot say, such as the values of a Teams meeting, an earlier time or the whole time zone, stands in lines of its own in that text (`X-CONTINUMAIL-VALUE`). The link to an online meeting is also there as `URL`, and Thunderbird shows it. Thunderbird has no place for the others (`meeting-values-kept`). A conversion back to Outlook restores each of them byte for byte, but only when the text is unchanged since the export. Outlook also lists the organiser as a receiver. The export has this person in the calendar text, and in To or Cc only if the stored header fields say so.

**Signed and encrypted mail.** It is stored as Outlook 16 stores it: S/MIME and PGP mail with its original bytes. Outlook shows the text and the files, and says that an S/MIME mail is signed. Signatures still verify after the way back. Editing such a mail in Outlook ends its signature, and Outlook asks first.

**OpenPGP mail in a PST that Outlook made.** Outlook keeps an encrypted mail as two files. The export makes one encrypted mail of them again. Outlook does not keep the descriptions of the files.

**A signed part inside a mail,** as many mailing lists send it. Outlook takes such a part to pieces and does not keep the bytes that were signed. In a PST that Outlook made, its signature is a file that nobody can check any more.

**The signature of the mail provider (DKIM).** The header field is kept as it was. The conversion does not check it, because that takes a key from the network. After the way back it still holds when the mail comes back byte for byte. Without the original, or after an edit, it holds only for a simple text mail, because other text is encoded anew. The result of the export counts both (`signatures`).

| Mail | In the PST | Report |
| --- | --- | --- |
| Damaged signed or encrypted mail | An ordinary mail with the protected part as a file | `protected-mail-changed` |
| Invitation, cancellation or answer for one meeting, when Outlook shows all it says, also a series, a whole day or one date of a series that an export of this converter wrote | A meeting item of Outlook | None, nothing is missing |
| Any other invitation, cancellation or answer | An ordinary mail with a calendar file. Outlook shows no buttons for it. The result is held back when that file is not a whole calendar in UTF-8 with the kind of the message in it, has another ending than `.ics`, is used as a picture or is sealed in a signed mail, and when the mail is damaged | `meeting-mail-changed` |
| Mail attached to another mail | A message of Outlook that opens by itself, with people, text, files, categories and flag, also when it lies inside another attached one. Each keeps its own original, so an edit in one of them leaves the others exact | None, nothing is missing |
| Mail inside another one without being marked as an attachment, or returned in a delivery report | A message of Outlook, as above | None, nothing is missing |
| Attached mail that is empty or without any header field, or inside more than 16 others | An `.eml` file with every byte of it | `attached-email-fallback` for the depth |
| Delivery report (bounce) | An ordinary mail. Its details are the file `details.txt`, and returned header fields are a text file. Outlook's own window for reports would hide the files and the receiver | None, nothing is missing |
| Read receipt, or one for a mail that was deleted unread | A receipt of Outlook. The other fields for programs come back on export, unless Outlook says something else about the receipt by then | None, nothing is missing |
| Any other receipt, or one with files or CC. The window for receipts hides these | An ordinary mail with the details as `details.txt` | None, nothing is missing |
| Mail with several people in `Sender` | Outlook shows the first. All of them are in the internet headers of the mail (File, Properties), and come back on export if the sender was not changed | `additional-sender` |
| Name of a person with more than 4,088 characters | The start of it, because Outlook crashes when it copies a mail with such a name. The internet headers have the whole name, and it comes back on export. When they do not have it, the output is withheld (`person-name-cut`) | `person-name-shortened` |
| Mail with several authors | Outlook shows the first. A reply goes to all of them, as in Thunderbird. All of them come back on export if the mail was not changed | `additional-from` |
| Mail that asks for a reply to very many people, about 80 or more | Outlook cannot open such a mail, so a reply goes to the first of them. The internet headers have them all, and all come back on export if the mail was not changed | `reply-addresses-shortened` |
| Subject of more than 253 characters | Outlook shows the start. All of it is stored, found by a search and comes back on export | `subject-shown-shortened` |
| Text behind the last boundary of a mail, where Outlook and Thunderbird show nothing | Kept in the PST, and comes back on export. When it is another mail or a file, the result counts as damaged | `text-behind-end`, `mail-holds-more` or `source-data-damaged` |
| Mail whose original bytes cannot be kept, such as one with more than the allowed size of header fields | Converted as usual. It comes back in another form. The result is held back, and you can choose to keep it | `original-not-kept` |
| Folder name with control characters, or of spaces only | Outlook shows it with spaces in their place, or as "Folder". The exact name is kept with the folder (`ContinuMailFolderName`) and comes back on export, unless the folder got a new name in Outlook. The folder of an address book or a calendar keeps its exact name in the same way, and is "Address book" or "Calendar" when nothing of the name can be shown. The report has a notice. When the exact name cannot be kept, because two folders were put into one or the index is missing, the conversion is incomplete | `invalid-folder-name` |
| Mail that got its priority in Thunderbird, by the user or a filter | Outlook has the priority. The original comes back byte for byte, with one line more that says the priority (`X-Priority: 1 (set in Thunderbird)`), because Thunderbird has no other place for it in a mail file. A conversion to PST takes that line out again | None, nothing is missing |
| Sender in the internet headers that Outlook does not show, such as a service that sent the mail for somebody | The mail has the sender of Outlook, so a reply and the list of mail are as in Outlook. The old line stays readable as `X-ContinuMail-Stored-Sender` | `sender-line-kept`, as a notice |
| Type of a part that no program can read (`Content-Type: text`, `pdf`, or empty) | Outlook gets the nearest type: text stays text, a file stays a file. With its original, the mail comes back byte for byte. Without one, the old type is kept beside the mail and is written again, except a character set that stands in the wrong place | `content-type-malformed` (notice, only without an original) |
| Mail whose kept original is damaged in the PST | Exported from what Outlook shows. The result does not call it edited | `original-damaged` |

**Delivery reports and receipts from Outlook.** The export writes them as `multipart/report`. Outlook lists the people whom a mail did not reach as the receivers of the report. They go to the part for programs, each with status, reason, server and text, and the receivers come from the stored header fields. Values that this part has no field for are kept in fields that begin with `X-`. If the PST does not say whether a person or a program sent a receipt, the export does not say so either. If something does not fit, the report says `special-item-partial`. A report that goes to Thunderbird and back to Outlook is an ordinary mail there.

**Gmail labels.** In a Google Takeout file, the read state, the star and drafts are labels in the language of the account, and nothing says which language that is. All labels of the file together show it.

| What is known | What happens |
| --- | --- |
| The language, and Gmail's word for unread | Read state, star and draft are set. Gmail's own labels are left out, all others become categories |
| The language, but the word for unread is not certain | As above, and the read state is reported as unknown (`gmail-language-unknown`) |
| Not even the language | Every label becomes a category. No state is taken from them, and that is reported |
| A label that may be one of Gmail's own, but was never seen in an export | It is kept as a category and reported (`gmail-labels-unverified`). For languages in which nobody has seen Gmail's words for opened and archived mail, this is every label without a slash |
| Two words for the same in one file, such as `Trash` and `Bin` | One is Gmail's and one is the user's. Both are kept as categories and reported. Two words for a star or a draft set neither |
| Another spelling with capitals, such as `archived` | A label of the user, so a category |

The words for unread were seen in real exports in English, French and Brazilian Portuguese. Those of the other languages come from Google's help, from programs that people wrote for their own export, and for Danish from an old test of this project. In every language, the read state counts only when the word for unread is in the file, or when the file has no label that could be another word for it.

---

### What the check of a finished PST does not compare

The finished PST is opened again, and every value of every item is compared with what was converted, or with another value that it must agree with. A value that the check does not know counts as a difference (`readback-mismatch`). Not compared are:

- Numbers that are made by chance for each item and person: the search key (that no two views share one is checked), and the conversation index of an item that has none in Thunderbird.
- The sizes of items and files, and the numbers of rows inside the file. The content itself is compared.
- When the item was made and last changed, for mail, views, contact groups and changed dates, and when a contact was made. Thunderbird does not have these times, so the PST has the time of the conversion.
- The parts of the stored time zone that are not used: the check compares the name of the zone and its distance from UTC in each month.

## 📅 Calendar

_Thunderbird events → PST appointments_

A calendar can be in the profile or be an `.ics` file on this computer, and both go the same way. The file is read as Thunderbird reads it: of two items with one ID the last one counts, and a file that is damaged or not UTF-8 has nothing to show. The report says so in both cases. A file that is not at its address any more is taken from the folder `Calendars` of the profile, when no other calendar can be meant by its name. That does not prove that it is the right one, so the conversion is not called complete (`profile-calendar-file-moved`).

Invitations from Outlook and Exchange have lines of their own, which Thunderbird keeps and does not show. `X-MICROSOFT-CDO-BUSYSTATUS` becomes "Show as", with "out of office" and "working elsewhere", `X-MICROSOFT-CDO-IMPORTANCE` becomes the importance, and `CLASS:X-PERSONAL` becomes "Personal". What Thunderbird shows wins: an event that was made free there is free, one with a priority has that one, and an invitation that you accepted is not tentative any more. The line is then in a user-defined field.

The line `X-CONTINUMAIL-VALUE`, in which the export keeps what Thunderbird has no place for, is read again. "Out of office" comes back while the event still takes up its time, and "waiting" or "put off" while the task has no state in Thunderbird. Who changed the item last comes back only when Thunderbird did not change it since. When Thunderbird says something else, that counts, and the old value is dropped without a word. The ID of a meeting, a pattern that could not be read and the values of a task that was given to somebody stay as text in a user-defined field (`values-in-user-fields`).

**Status:** See the class of each row. Every value in the source is looked for in what goes into the PST, and the dates of a series are worked out again and compared, both apart from the conversion itself (`item-value-missing` if something is not right). [What this does not compare](#what-the-check-of-a-series-does-not-compare) is listed below. The finished PST is then read again and compared with that (`readback-mismatch` if a value differs).

```
┌─────────────────────────┬────────────────────────────┬──────────┬──────────────────────────────┬───────────────────────────────────────┐
│ Source field            │ Goes to                    │ Status   │ Notes / Why                  │ MAPI property                         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Title                   │ Subject                    │ Verified │ Over 255 letters: see below  │ PidTagSubject                         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Start, end, time zones  │ Start, end, both time      │ Verified │                              │ PidLidAppointmentStartWhole, EndWhole │
│                         │ zones                      │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Time without a zone     │ Time of this computer's    │ Limited  │ Outlook needs a zone         │ PidLidAppointmentTimeZoneDefinition…  │
│                         │ zone                       │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ All day                 │ All day                    │ Verified │                              │ PidLidAppointmentSubType              │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Description             │ Text, plain and formatted  │ Verified │                              │ PidTagBody, PidTagHtml                │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Location                │ Location                   │ Verified │ Over 255 letters: see below  │ PidLidLocation                        │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Categories              │ Categories                 │ Verified │ Colours: see below           │ PidNameKeywords                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Priority                │ Importance                 │ Limited  │ Three steps. Another number  │ PidTagImportance                      │
│                         │                            │          │ is in a field                │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Privacy                 │ Sensitivity, private mark  │ Verified │                              │ PidTagSensitivity, PidLidPrivate      │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Show time as, tentative │ Show as                    │ Verified │ Both at once: one is in a    │ PidLidBusyStatus                      │
│                         │                            │          │ field                        │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Confirmed               │ Status in a field          │ Limited  │ Outlook has no such state    │ Thunderbird: … field                  │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Cancelled               │ Cancelled, and "Canceled:" │ Limited  │ The title changes. A field   │ PidLidAppointmentStateFlags,          │
│                         │ in front of the title      │          │ keeps the old one            │ PidTagSubject, Thunderbird: … field   │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Reminder                │ Reminder                   │ Limited  │ One, the earliest still      │ PidLidReminderDelta, SignalTime       │
│                         │                            │          │ open. All others are in      │                                       │
│                         │                            │          │ fields. It rings, see below  │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Closed, put off         │ No reminder, later         │ Verified │                              │ PidLidReminderSet, SignalTime         │
│                         │ reminder                   │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Organizer, people       │ Organizer, people          │ Limited  │ Roles and answers that       │ (recipient table)                     │
│                         │                            │          │ Outlook does not have are in │                                       │
│                         │                            │          │ fields                       │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Whose meeting, answer   │ Organizer or guest, and    │ Verified │ From your identities, logins.│ PidLidAppointmentStateFlags,          │
│                         │ the answer                 │          │ Without any, all are yours   │ PidLidResponseStatus, PidLidFInvited  │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Person without address  │ Name, role and answer in   │ Limited  │ Outlook needs an address     │ Thunderbird: … field                  │
│                         │ fields                     │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Repeats                 │ Series                     │ Limited  │ Some need several items, see │ PidLidAppointmentRecur                │
│                         │                            │          │ below                        │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Changed, deleted dates  │ Changed, deleted dates     │ Limited  │ Some become items of their   │ PidLidAppointmentRecur                │
│                         │                            │          │ own                          │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Files in the item       │ Files                      │ Verified │                              │ (attachment table)                    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Links to the web        │ Link in the attachments    │ Limited  │ Opens with https only        │ PidTagAttachLongPathname              │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Files on this computer  │ File, or the link          │ Partial  │ Only files in the profile    │ (attachment table)                    │
│                         │                            │          │ are put in                   │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Web address, comments,  │ Fields of their own        │ Limited  │ Outlook has no field and no  │ Thunderbird: … field                  │
│ contact, position,      │                            │          │ Join button for them         │                                       │
│ resources, related      │                            │          │                              │                                       │
│ items, online meeting   │                            │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Properties that         │ Fields of their own        │ Limited  │                              │ Thunderbird: … field                  │
│ Thunderbird does not    │                            │          │                              │                                       │
│ know                    │                            │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Created, last change    │ Created, modified          │ Verified │                              │ PidTagCreationTime, LastModification… │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Meeting identity        │ Meeting identity           │ Verified │ Only what came from Exchange │ PidLidGlobalObjectId                  │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Sequence number         │ Sequence number            │ Limited  │ Outlook does not show it     │ PidLidAppointmentSequence             │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Other UID, marks of     │ Nothing                    │ Omitted  │ They say nothing about the   │ —                                     │
│ Thunderbird and of the  │                            │          │ event                        │                                       │
│ server                  │                            │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Name of the calendar    │ Name of the folder         │ Verified │                              │ PidTagDisplayName                     │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Colour of the calendar  │ A value of the folder that │ Limited  │ Outlook shows a colour of    │ ContinuMailCalendarColor              │
│                         │ only ContinuMail reads     │          │ its own. Reported            │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Order of the calendars  │ Nothing                    │ Omitted  │                              │ —                                     │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Calendar that is not    │ Nothing                    │ Omitted  │ Reported. Turn on Offline    │ —                                     │
│ stored in the profile   │                            │          │ Support in Thunderbird       │                                       │
└─────────────────────────┴────────────────────────────┴──────────┴──────────────────────────────┴───────────────────────────────────────┘
```

**Fields of their own.** What Outlook has no field for goes into a user-defined field of the item, with "Thunderbird:" before its name. Outlook lists them under Developer > Design This Form > (All Fields), and a folder view can show them as columns. The report counts such items (`values-in-user-fields`). This holds for contacts and tasks too.

**Mail that is not on this computer.** Thunderbird can show mail that it never downloaded. The converter reads only files, so such mail is not converted. It is counted and reported (`mail-not-on-this-computer`), and the run is incomplete. To convert it, open Account Settings > Synchronization & Storage in Thunderbird, keep the messages of the account on this computer, of any age and size, wait until they are downloaded, and convert again. If nothing else went wrong, you can keep the partial result. It is named "(partial)", and its report stays incomplete. A local folder is different: if its file has lost mail that the index lists, that mail cannot be downloaded again. The app says so and asks whether to leave the result withheld or to continue without that mail. Look for the folder in a backup first. A folder that Thunderbird never opened has unknown content, and is reported without a number of mails. The old folder of an account that was removed from Thunderbird is only noted (`removed-account-mail-not-here`, `removed-account-folder-not-here`), when the settings show for certain that no account uses it. The mail of it that is on this computer is converted. Mail that Thunderbird had stored here and that is gone is still reported as missing.

**Files of your own beside the mail.** A zip, a document, a picture or a text that lies among the mail files is no mail, and is left out with a note (`profile-foreign-file`). That holds only when it is certain: the start of the file fits its ending, a text has no trace of a mail in it, and Thunderbird lists no mail for it. Any other file can be a damaged mail file, and makes the result incomplete.

**A local folder without its mail file.** When the index lists no mail, it is an empty folder and only noted (`empty-folder-file-missing`). When the index cannot be read or contradicts itself, the result is incomplete.

**Calendars that are only online.** Thunderbird shows them without storing them, so the converter has nothing to read. Before the start, the app names them. The result is converted with a known limitation (`profile-calendar-not-in-profile`), with the number of such calendars.

**Gmail shows one mail in several folders.** Thunderbird can have the mail in "All Mail" only, while the inbox and other labels list it too. The converter puts it in every folder that lists it, each with the read state, star and tags of that folder (`mail-taken-from-other-folder`). It does so only when all of this holds: Gmail gave both the same mail ID, every index of the account that can be read agrees on the Message-ID, date, subject, sender and size, and the stored mail has exactly the size and the Message-ID that the missing one must have. Otherwise the mail counts as missing. Other mail servers give Thunderbird no such ID, so there a mail that is missing in one folder stays missing, also when another folder has one with the same Message-ID (`possible-copy-elsewhere`). Two different mails can share a Message-ID. Folders with one file per message (Maildir) are converted like the others. Files in them that are not where a message belongs are counted (`maildir-file-not-read`).

**Deleted while the server could not be reached.** Thunderbird keeps such an appointment or task in the calendar until the next sync, and does not show it. It is not converted, and the report says how many there were (`calendar-item-deleted-offline`). One that was added or changed offline is converted like any other.

**Empty calendars and address books.** They become empty folders, unless you leave out empty folders. A calendar of a server that has no entries in the profile can be empty, or was never loaded. It is an empty folder too, and the report says so (`profile-calendar-nothing-stored`). A calendar that has only tasks becomes a task folder. The other way, an empty folder for contacts becomes an empty address book, and one for appointments or tasks an empty calendar. A hidden folder of a program does not. A calendar in Thunderbird can hold both kinds, so an empty task folder comes back as an empty calendar.

**Files without a name.** Outlook cannot open a file that has no name, so it gets one, such as `attachment-1.pdf`. A note at the file says that the name is ours, and an export leaves it out again. If you give the file another name in Outlook, yours stays. A file of a type that is not common gets a name without an ending. This holds for appointments and tasks too.

A PST gets at most about 500 different names of fields, because each one makes the file larger. After that, further values share one field, "More values", each with its name in front. More than ten values with one name share a field too.

**Titles and places of more than 255 letters** are written whole. Outlook reads the first 255, so the whole text is in a field as well.

**What holds a result back.** A value that the PST has in full, but that Outlook shows in another way or only in a user-defined field, is a known limitation. The report names its kind and the result is handed over. A value that is missing, or that could not be read or compared, makes the result incomplete.

**Seconds.** A single appointment keeps the seconds of its start, end and reminder. A series has whole minutes in Outlook, so its exact times are in fields (`seconds-rounded`).

**The next reminder of a series.** A series that began long ago has the time of its next reminder, as Outlook writes its own series. With the time of the first date, Outlook 16 switched off the reminder of the whole series.

**The hour that comes twice.** When summer ends, the clock shows one hour twice. The import keeps the exact moment of each date of a repeated task, and the export takes the moment of a moved appointment from the item of that date. A PST of an older build has only the clock time of a changed or finished task. When that fits two moments, the file has the day alone and the report says so (`calendar-task-time-unclear`).

**Thunderbird near a change of the clock.** Of two equal hours Outlook means the first and Thunderbird 162 and ESR 153 the second, and they put a time in the hour that spring leaves out an hour too early. Thunderbird also stores a time as its moment and turns it back into a clock time with the wrong offset near a change. So a time with a time zone is right at first and an hour wrong after a restart: in Paris at 03:00 and 03:30 in spring and from 02:00 to 02:30 in autumn, in New York from 21:00 the evening before to 01:30, in Sydney for about ten hours. The export works out what Thunderbird will show for each line, before and after a restart, and writes one that is right:

- The line with its time zone, where that is right. Those are nearly all. In the first of two equal hours in America Thunderbird shows it right and counts it as an hour later, so the reminder is written as a moment.
- Else the time in UTC, where Thunderbird shows that right.
- Else the clock of this computer without a time zone, and the reminder as a moment (`calendar-time-without-zone`). This is right as long as the computer keeps its time zone.
- A series whose first date is at such a time has no time zone at all when it is that of the computer. Else the rule begins at the next date that is right, and the dates before it are written one by one.
- A date of a series at such a time is written by itself, for the next 20 years. The report says when there are later ones (`calendar-hour-later`). In the hour that comes twice or not at all it is an event of its own.
- A series of Outlook with a number of dates over the hour that spring leaves out has its last date in the file and not the number. Outlook and Thunderbird count the date in that hour, and RFC 5545 does not. The import puts the number back.
- An item that begins in the first of two equal hours and ends in the second can have no line that is right. It is in UTC, and the report says so (`calendar-hour-wrong`).
- A series that itself begins in the hour that spring leaves out has only its first date in the file (`calendar-series-unreadable`).

An invitation inside a mail has the same trouble once you accept it. One for a single meeting is written in UTC when only that is right, with its time zone beside it. A series keeps its time zone, and the report says when it has such dates (`invitation-near-clock-change`). An invitation that comes back unchanged from this converter keeps the text of its sender, and says nothing.

The exact line is in a hidden one, `X-CONTINUMAIL-TIME`. The import puts it back unless the time was changed in Thunderbird. When Thunderbird itself saved a wrong time after a restart, nobody can know the right one, and the import takes it as it is.

**Reminders over a change of the clock.** Thunderbird counts a reminder on the clock: a day before 09:00 is 09:00. Outlook counts minutes. A single item has the minutes that give the right moment. So has a changed date of a series, and a date that is an appointment of its own. A series has one number of minutes for its other dates, so just after the clock changes a long reminder would come an hour earlier or later than in Thunderbird. Every such date of the next 20 years gets minutes of its own, as when the reminder of one date is changed in Outlook. Outlook shows only one date of a series over about 8 KB, so a series with many such dates becomes several, one after the other (`recurrence-split`). For a daily one with a reminder a week before, these are three. The report gives the number of the dates after that, up to 60 years ahead (`reminder-clock-change`). This is a known limitation. Outlook makes the next date of a repeated task itself, and goes by the clock of its computer, as Thunderbird does (seen in Outlook 16). So only a task from a time zone that changes its clock on other days than the computer has another time, and the report says so.

**Reminders and the To-Do List.** Outlook rings and fills the To-Do List for an opened PST only when the PST has a setting and three search folders. That is what the box "Display reminders and tasks from this folder in the To-Do Bar" makes. The converter writes the same into each PST with an active reminder, an open task or a flag for the To-Do List, with the conditions and the rows that Outlook 16 wrote itself. A PST without such items stays as it was. Overdue reminders can ring as soon as the PST is opened, also those of a calendar whose reminders were turned off in Thunderbird. Flagged mail in the Deleted Items folder of the PST is left out. Mail in folders named Junk, Drafts or Trash is not, because an added PST does not tell Outlook what these folders are. `--no-todo-bar`, `"includeToDoBar": false` or the choice in the app leaves it out. The items and their reminders are in the PST either way.

**A reminder with a fixed date in a series.** Thunderbird reminds once at that time. In Outlook the reminder is on the first date after it, not on every date, and its text is in a field (`reminder-at-fixed-time`). A repeated task has it only in the field.

**What is not carried over.** The internal number of an item (UID), the time at which a server sent it (DTSTAMP) and Thunderbird's own notes on sending, such as `X-MOZ-GENERATION`.

**Repeats.** The dates are the same as in Thunderbird, but Outlook cannot show every rule as one series:

| In Thunderbird | In Outlook | Report |
| --- | --- | --- |
| A rule that Outlook has | One series | None |
| A rule that Outlook does not have, such as the 1st and 15th, or extra dates | Several items that together show the same dates | `recurrence-split` |
| A rule without an end that Outlook cannot go on with for ever | The items end far in the future | `recurrence-end-added`, a known limitation |
| A rule without an end that is too irregular to go on with for 20 years, or a task that would become more than 100 tasks | Later dates are missing | `recurrence-cut-short` |
| A repeated task with dates that Thunderbird leaves out | One task. Its pattern leaves the same dates out, and Outlook 16 passes over them | None |
| A repeated task of another time zone, when its day or the clock time of its reminder is not the same all year on this computer | One task for each clock time of the reminder, for 20 or 60 years ([below](#a-repeated-task-of-another-time-zone)) | `recurrence-split`. Without an end also `reminder-clock-change` when one more task goes on after the 20 years, which is a known limitation, or `recurrence-end-added` when dates after 60 years are missing, also a known limitation. If they end after 20 years, the result is not complete |
| A series with so many deleted and changed dates that its pattern is larger than 8,000 bytes, for example 80 dates with a title and a place of their own. Outlook 16 shows only one date of a series over about 8 KB, also when it made the series itself | Several series, one after the other, that together show the same dates. The export makes one of them again when none was changed | `recurrence-split` |
| Dates for which Windows has other rules for the time zone than IANA, such as Morocco during Ramadan | Up to 100 become appointments of their own at the right time | `recurrence-split` |
| More of these dates, or in years for which the rules are a forecast. On Linux and macOS every such zone, because the rules of Windows are not known there | Outlook shows them at another time | `series-zone-differs` |
| A series without a time zone when the clock changes within its first date | Every date has the hours that the clock counts, as in Thunderbird, and the first one ends when it says | None |
| A series with a time zone when the clock changes within its first date | Every date ends when Thunderbird shows it, which for the first one is an hour off its stated end. That end stays in the item | None |
| The same when the first date becomes an item of its own | The first date has its stated end, and Thunderbird shows it an hour off | `series-zone-differs` |
| A changed date with other people or files than the series, also when only that date is a meeting, when somebody has another role or name there or no address, when other times may be proposed for that date only or for all others, when it takes place in a cancelled series, or when it is a whole day in a series with times (or the reverse) | The date itself has them, as seen in Outlook | None |
| A cancelled appointment | Its title begins with "Canceled: ", and its reminder is off, because Thunderbird does not remind of it. So a cancelled meeting that still reminded in Outlook is silent after the way to Thunderbird and back. The minutes are kept | `event-cancelled` |
| A changed date that was cancelled | The date itself is cancelled, and the series names it in a user-defined field. Its title begins with "Canceled: ", because Outlook shows no other sign of it for your own meetings. An export gives the old title back, unless you changed it | `event-cancelled` |
| A changed date that has another category, privacy, organizer or time zone, or has seconds in its time. Outlook showed the value of the series there, or put it back at the next change. Also one from which somebody without an address is missing, because Outlook brings that person back at the next change, and one that lies outside the rule or lacks a value which the series has in a user-defined field | An appointment of its own, and the date is taken out of the series | `occurrence-separate` |

### What the check of a series does not compare

The dates are worked out by code of its own, which gives the same dates as Thunderbird 162 for 107 of the 118 rules that were recorded from it. The other 11 are of the kinds below. Series of these kinds are converted, but their dates are **not checked**, and the report says so (`series-dates-unchecked`), apart from the last kind, which has a code of its own:

- Rules with `BYWEEKNO`, `BYYEARDAY`, `BYHOUR`, `BYMINUTE` or `BYSECOND`, rules that repeat by the minute or faster, `EXRULE`, rules that repeat by the hour without an end, over a change of the clock or with further parts, and parts or parameters that are not known.
- Yearly rules with days of the month or numbered weekdays (`20MO`) but no month, and yearly rules on a day that one of their months does not have in every year. A rule of every year, or every second, fourth or eighth year, from 29 February is compared: Thunderbird shows 1 March in the other years, and the PST has further series for those. When it has no end, 1 March 2100 is missing in Outlook.
- `BYSETPOS` in a daily rule or without days, `BYMONTHDAY` or numbered weekdays in a weekly rule, numbered weekdays in a daily rule, `COUNT` together with `UNTIL`, and an interval of 1,000 or more.
- An extra date with a time in a series of whole days, and one without a time in a series with times.
- A series in a time zone that is not known by its name or by rules that Outlook can have, or whose first date is at an hour that the clock skips. Also a series whose first date Thunderbird no longer has, when changed dates are all that is left of it.
- A series for which `recurrence-parse-failed`, `timezone-unresolved`, `event-start-substituted` or one of the `task-recurrence-` codes and `task-completed-recurrence` already say that it is not whole.

A deleted date that takes nothing out, such as a time in a series of whole days, changes nothing in Thunderbird or Outlook. The line is kept in the field "Repeat rule" (`values-in-user-fields`).

There are also limits:

- A rule without an end is compared until its dates come round again: 28 years, or more when it skips months or years, up to 400. A rule that counts only days or weeks is compared for 400 dates. After that, it is checked that the series goes on, and each date that the source adds or takes out. A rule with an end is compared for up to 40,000 days.
- When `recurrence-cut-short` or `recurrence-end-added` says that dates are missing, further missing dates are not reported again. Dates too many still are.

---

## 👥 Contacts

_Thunderbird address books → PST contacts and contact groups_

**Status:** See the class of each row. Every value in the source is looked for in the place that Outlook has for it, apart from the conversion itself, and only what does not fit there in the fields (`item-value-missing` if it is not there). [What this does not compare](#what-the-check-of-a-contact-does-not-compare) is listed below. The finished PST is then read again and compared with that (`readback-mismatch` if a value differs).

```
┌─────────────────────────┬────────────────────────────┬──────────┬──────────────────────────────┬───────────────────────────────────────┐
│ Source field            │ Goes to                    │ Status   │ Notes / Why                  │ MAPI property                         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Display name            │ Full name, File as         │ Verified │                              │ PidTagDisplayName, PidLidFileUnder    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Name parts, nickname    │ Name parts, nickname       │ Verified │                              │ PidTagGivenName, PidTagSurname, …     │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ E-mail addresses        │ E-mail 1 to 3              │ Limited  │ More, and their kinds, are   │ PidLidEmail1EmailAddress, …           │
│                         │                            │          │ in fields                    │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Phone, fax, pager       │ Phone numbers by kind      │ Limited  │ More than Outlook has room   │ PidTagBusinessTelephoneNumber, …      │
│                         │                            │          │ for are in fields            │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Addresses               │ Business, home, other      │ Limited  │ More, and a second line, are │ PidLidWorkAddressStreet, …            │
│                         │                            │          │ in fields                    │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Company, department,    │ Company, department, job   │ Verified │ A second one is in a field   │ PidTagCompanyName, PidTagTitle, …     │
│ title, role             │ title, profession          │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Birthday, anniversary   │ Birthday, anniversary      │ Verified │                              │ PidTagBirthday, WeddingAnniversary    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ The same without a year │ Date in 1604, and in a     │ Limited  │ Outlook needs a year         │ PidTagBirthday, WeddingAnniversary    │
│                         │ field                      │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ The same when it is no  │ Field, as it is written    │ Limited  │ No date is made up. Reported:│ Thunderbird: Birthday                 │
│ whole date, as only a   │                            │          │ contact-birthday-unreadable  │                                       │
│ year                    │                            │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Web pages               │ Business and personal page │ Verified │ More are in fields           │ PidTagBusinessHomePage, PersonalHome… │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Messengers              │ IM address                 │ Limited  │ One. More are in fields      │ PidLidInstantMessagingAddress         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Notes                   │ Notes                      │ Verified │                              │ PidTagBody                            │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Photo                   │ Photo                      │ Verified │ JPEG, PNG, GIF, BMP          │ (attachment table)                    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Photo in WebP           │ Photo that is not shown    │ Partial  │ Outlook cannot show it       │ (attachment table)                    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Photo that is only a    │ Link in a field            │ Partial  │ Nothing is fetched           │ Thunderbird: … field                  │
│ link                    │                            │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Categories, gender,     │ Categories, gender,        │ Verified │                              │ PidNameKeywords, PidTagGender, …      │
│ language                │ language                   │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Custom 1 to 4           │ User field 1 to 4          │ Verified │                              │ PidLidContactUserField1, …            │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Spouse, children,       │ The same fields            │ Verified │ A second one, or a link to   │ PidTagSpouseName, …                   │
│ manager, assistant,     │                            │          │ another card, is in a field  │                                       │
│ free/busy address       │                            │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ X.509 certificate       │ Certificates               │ Verified │ Another key is in a field    │ PidTagUserX509Certificate             │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Phonetic names          │ Phonetic names, and fields │ Limited  │ Outlook shows them only with │ PidLidYomiFirstName, YomiLastName     │
│                         │                            │          │ Japanese installed           │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Time zone, position,    │ Fields of their own        │ Limited  │                              │ Thunderbird: … field                  │
│ key, other relations,   │                            │          │                              │                                       │
│ unknown properties      │                            │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Last change             │ Modified                   │ Verified │                              │ PidTagLastModificationTime            │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ ID of a card or a list  │ A named value              │ Verified │ Outlook does not show it     │ ContinuMailUid                        │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Contact in which nobody │ Left out                   │ Limited  │ There is nothing in it.      │ N/A                                   │
│ ever wrote anything     │                            │          │ Reported: contact-empty      │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Mailing list            │ Contact group              │ Verified │ Nickname is in a field       │ PidLidDistributionListMembers         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Member without e-mail   │ Name in a field of the     │ Limited  │ A group needs an address     │ Thunderbird: … field                  │
│                         │ group                      │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Member whose card       │ Missing from the group     │ Limited  │ Reported:                    │ N/A                                   │
│ cannot be read          │                            │          │ group-member-missing         │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Name of the address     │ Name of the folder         │ Verified │                              │ PidTagDisplayName                     │
│ book                    │                            │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Card number, counters,  │ Nothing                    │ Omitted  │ They say nothing about the   │ —                                     │
│ remote content allowed  │                            │          │ person                       │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Directory on a server   │ Nothing                    │ Omitted  │ Reported. Not in the profile │ —                                     │
└─────────────────────────┴────────────────────────────┴──────────┴──────────────────────────────┴───────────────────────────────────────┘
```

When a contact has the categories `Work` and `work`, the second spelling is in a field. The members of contact groups are only checked in the finished PST (`readback-mismatch`).

A contact without a name shows its company, e-mail address or phone number in Outlook. No name is made up.

### What the check of a contact does not compare

- Which place a value should have, for lines of the vCard that Outlook has no place for. They are looked for in all fields.
- Spaces before and after a value.
- With a vCard, the old rows of the address book that say the same as the vCard. Thunderbird does not show them. Own fields 1 to 4 and rows of other programs are compared.
- How a value is written, such as `VALUE`, `ENCODING`, `CHARSET` and `PID`.

---

## ☑️ Tasks

_Thunderbird tasks → PST tasks_

**Status:** See the class of each row. Every value in the source is looked for in what goes into the PST, and the dates of a series are worked out again and compared, both apart from the conversion itself (`item-value-missing` if something is not right). [What this does not compare](#what-the-check-of-a-series-does-not-compare) is listed below. The finished PST is then read again and compared with that (`readback-mismatch` if a value differs).

```
┌─────────────────────────┬────────────────────────────┬──────────┬──────────────────────────────┬───────────────────────────────────────┐
│ Source field            │ Goes to                    │ Status   │ Notes / Why                  │ MAPI property                         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Title                   │ Subject                    │ Verified │ Over 255 letters: see below  │ PidTagSubject                         │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Description             │ Text, plain and formatted  │ Verified │                              │ PidTagBody, PidTagHtml                │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Start, due              │ Start date, due date       │ Limited  │ Outlook has days only. The   │ PidLidTaskStartDate, TaskDueDate      │
│                         │                            │          │ time is in a field           │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Done, on which day      │ Complete, date completed   │ Limited  │ Outlook has days only. The   │ PidLidTaskComplete, TaskDateCompleted │
│                         │                            │          │ time is in a field           │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Percent, in process     │ % complete, status         │ Limited  │ A finished task has 100 %.   │ PidLidPercentComplete, TaskStatus     │
│                         │                            │          │ Another number or status is  │                                       │
│                         │                            │          │ in a field                   │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Cancelled               │ Deferred, status in a      │ Limited  │ Outlook has no such state    │ PidLidTaskStatus                      │
│                         │ field                      │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Priority                │ Importance                 │ Limited  │ Three steps. Another number  │ PidTagImportance                      │
│                         │                            │          │ is in a field                │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Privacy, categories     │ Private mark, categories   │ Verified │                              │ PidTagSensitivity, PidNameKeywords    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Reminder                │ Reminder                   │ Limited  │ One, at any time. All others │ PidLidReminderTime                    │
│                         │                            │          │ are in fields. It rings, see │                                       │
│                         │                            │          │ Reminders and the To-Do List │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Closed, put off         │ No reminder, later         │ Verified │                              │ PidLidReminderSet, SignalTime         │
│                         │ reminder                   │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Repeats                 │ Repeated task              │ Limited  │ Counts from the start. Some  │ PidLidTaskRecurrence                  │
│                         │                            │          │ need several tasks           │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Changed, finished dates │ Tasks of their own         │ Limited  │ Outlook has one current date │ PidLidTaskRecurrence                  │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Files, links            │ Files, links               │ Partial  │ As in the calendar           │ (attachment table)                    │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Location, people, web   │ Fields of their own        │ Limited  │                              │ Thunderbird: … field                  │
│ address, related items, │                            │          │                              │                                       │
│ unknown properties      │                            │          │                              │                                       │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Created, last change    │ Created, modified          │ Verified │                              │ PidTagCreationTime, LastModification… │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ Sequence number         │ Field of its own           │ Limited  │                              │ Thunderbird: … field                  │
├─────────────────────────┼────────────────────────────┼──────────┼──────────────────────────────┼───────────────────────────────────────┤
│ UID, marks of           │ Nothing                    │ Omitted  │ They say nothing about the   │ —                                     │
│ Thunderbird             │                            │          │ task                         │                                       │
└─────────────────────────┴────────────────────────────┴──────────┴──────────────────────────────┴───────────────────────────────────────┘
```

A task with a completion date or 100 % is finished, as in Thunderbird, also when its status says something else. One between 1 and 99 % is in progress.

**Finished dates of a repeated task.** A date that you ticked off in Thunderbird becomes a finished task of its own, and the repeated task in Outlook goes on with the next open date. When you finished the whole task, Thunderbird shows every date as finished, and in Outlook each becomes a finished task. Without an end, or with more than 100 dates, it is a single finished task with the rule in a field (`task-completed-recurrence`). On the way back they are one task again, as long as nobody changed them. When every date was ticked off by itself, Outlook has only the finished tasks. The repeated task that Thunderbird keeps behind them comes back too, with everything it had. When you delete the finished tasks in Outlook, the open one comes back from its own date on (`calendar-event-apart`). A date that you tick off in Outlook comes back as a finished date of the task with its time, as [below](#a-repeated-task-of-another-time-zone) for a task of another time zone. This holds for a repeated task with a time of the day; one with days only has the finished dates as tasks of their own.

A start or due time becomes the day that the clock of the computer shows during the conversion. The fields "Start time" and "Due time" have the time on that clock. When the task has another time zone, or none, the fields "Start time zone" and "Due time zone" name it: the later dates of a repeated task have the same time in that zone, not always on this clock.

#### A repeated task of another time zone

Outlook has no time zone for a task. It makes each next date itself when you tick one off: the next day of the pattern, with the reminder at the same clock time of the computer. A task from Tokyo at 18:00 with a reminder 15 minutes before rings at 09:45 in Copenhagen in winter and at 10:45 in summer, and one at 07:30 is on the day before in winter only. One pattern cannot say that.

So such a task becomes one task for each clock time of its reminder, two in this example. The pattern of each leaves out the dates of the others. Without a reminder it is one task. A date that falls on another day than the pattern has is moved to that day inside the pattern. A day that would have two dates, as twice a year for a daily task around midnight, needs a second task, and a pattern that would be larger than Outlook was seen to follow is two tasks, one after the other. So a task for every day at 18:30 in New York is three tasks in Copenhagen: one for every day, and two, one after the other, for the earlier date of the two days of each year that have two. The task for every day always has the later date of such a day, also when the earlier one is left out, and its mark says so. Together the tasks show every date on its day with its reminder at the right moment for 20 years. The report counts the tasks (`recurrence-split`).

This rests on what Outlook 16 (16.0.20625) was seen to do with a PST, not on the file format, which wants a task pattern without such dates (MS-OXOTASK 2.2.2.2.15):

- It passes over a date that the pattern leaves out, and puts a moved date on its new day, with the reminder a whole number of days on. It did so for a pattern of 17,170 bytes with 4,280 dates left out, and after eight ticks.
- A moved date with a time of the day would stop it on that date for ever, and a date moved onto a day that has a date of its own would be lost. The converter writes neither: the writer refuses the first, the check of the import looks for both, and so does the fuzzer. An export does not go through a pattern with such a time (`calendar-series-unreadable`).
- Other programs that read the PST, and other versions of Outlook, were not tried.

What you must know:

- **After 20 years** one more task goes on without an end, when all dates are the same number of days apart from their days in the zone of the task. No date is missing then, but the reminder of these later dates is an hour off in a part of the year (`reminder-clock-change`). This is a known limitation, as for an appointment. When that number changes over the year, as for a task at 07:30 in Tokyo, the tasks end and later dates are missing (`recurrence-end-added`): after 60 years. A task every day takes six or seven tasks for that. An end after 60 years is a known limitation. If the patterns have no room for 60 years, the tasks end after 20, and that counts as not complete. The dates are worked out one by one and a pattern has room for about 4,280 dates left out. A rule that ends later by itself is converted whole when that fits, for up to 60 years. The rule itself is kept in the field "Repeat rule", and an export has it whole again.
- **The words of Outlook for the pattern**, such as "every Monday until 2046", do not say which dates are left out or moved. Each task has the same title.
- **Do not change the pattern in Outlook.** We expect that Outlook then writes a new pattern without the dates that are left out and moved, as it does for the changed dates of an appointment. This was not tried. That task would then show dates of the other tasks too, with its own clock time for the reminder. Other changes, such as the title or the text, are safe.
- **Ticking dates off is safe.** Outlook 16 keeps a finished copy of each ticked date, without the mark of the import. A click of a person leaves the fields with the times as they are, with the times of the first date. `MarkComplete()` of another program empties them. Both are known as a tick, and the times come from the mark in the task, which Outlook keeps. On the way back the tasks are the one task of Thunderbird again, each ticked date is a finished date of it with its time, and one whose copy you deleted is left out. That holds for dates of any of the tasks in any order, as the winters until March and then the summers, and for a task that is ticked off to its last date, which Outlook finishes itself without a copy. For this the export must see that nothing but the current date changed, which it does by three more checksums in the item. A value that Outlook sets itself at a tick is no change. A new title alone is no such change either: Outlook 16 leaves the old title as the topic of the item, so the export sees that nothing else is another, and the task comes back with its times and the new title (when a task is several in Outlook, all of them must have the new title). After any other change, such as hours of work, the tasks stay apart (`calendar-event-apart`): each comes back with the dates that Outlook shows for it, a left-out date as `EXDATE` and a moved one as `RDATE`, and with its time. A finished copy that fits two tasks alike is given to neither, and has its time when both tasks have the same. When the tasks cannot be one again, as when one of them is not exported, each of them and each finished copy is a task of its own, and the calendar is still handed over. Changing how the task repeats in Outlook 16 drops the dates that the pattern left out and moved, and leaves old bytes behind the new pattern: such a task comes back as a series with the new rule from the day it is on. Bytes behind a pattern that has dates left out or moved were never seen: such a task has its current date only (`calendar-series-unreadable`). A task that you finish on its last date, or a single task such as one of two dates with two clock times, has no copy: it is that finished date itself. When every date of the task is finished, no item shows the task itself any more, and each date stays a finished task with its day and its time.
- **A changed task keeps its time when that is certain.** Outlook never shows the time of a task, so nobody changes it there. When you give a task another day, rule or priority in Outlook, the new days get the time of before, in the time zone of the task. The file has only the days, the report says so and the export is not complete (`calendar-task-time-omitted`), when the days of a changed rule are other days in the zone of the task, when the clock skips or repeats the time on the new day, when the field with the time was changed too, or for a finished copy that fits no task any more.
- **The tasks have one title.** They differ in their start date, in the clock time of the reminder and in the dates that Outlook shows for them, and in nothing else: the converter adds no words to a title.
- **More than six clock times, a reminder in the hour that the clock shows twice, or a pattern that would be too large:** the task is converted as before, with single tasks where no pattern fits (`recurrence-cut-short` after 100) and the number of reminders at another time in the report (`reminder-clock-change`).
- The days are those of the computer that converted. On a computer with another clock Outlook shows the same days, which can then be the wrong ones, as for every task.

---

## 🎨 Category colours

_Mail tags + calendar/task categories → baked-in Outlook master category list_

**Status:** Partial. Outlook has 25 colours, and where they show depends on Outlook (below).

Category *names* convert as shown in the tables above (mail tags, calendar and task categories → the item's
`Keywords`/categories). Their *colours* are baked into every converted PST as the Outlook **master category
list** — an `IPM.Configuration.CategoryList` hidden configuration item in a top-level "Calendar" folder — so
the file carries its own name→colour mapping with no Outlook automation, no COM, and no separate step. Each
colour is the nearest of Outlook's 25 to the one Thunderbird shows: your own colour if set, otherwise
Thunderbird's default. If it differs, the report says so (`category-color-approximated`), and the exact
colour is kept in the PST for the way back. Outlook divides a name at a comma or
semicolon. Such a name gets a character that looks the same (`,` becomes U+201A, `;` becomes U+037E), so Outlook keeps it whole and with
its colour (`category-name-changed`). The exact name is kept in the item and comes back on export. A search in Outlook for the name with an ordinary comma does not find it. A name with a control character
keeps its name and has no colour (`category-name-unsupported`). Of a name of more than 255 characters Outlook gets the first 254 and `…` (`category-name-shortened`). When another name then looks the same, the output is withheld (`category-name-unsupported`). The whole name is kept in the item, for an appointment, task or contact in a field that Outlook shows, and comes back on export. Two tags with one name are one category in Outlook (`category-color-conflict`), but each mail notes which tag it had, and an export gives both back. The same holds for a tag and a calendar category with one name and two colours: Outlook shows both in one colour, the one of the tag. A category that only contacts have gets no colour, because Thunderbird shows none. Each PST contains colour definitions for its own items. The choice **List all tags in every PST** in the app, or the JSON setting
`includeAllCategories: true`, shares the complete category list, including unused profile tags, with
every output. Use it only when every recipient can see all category names.

**Where they show:** classic Outlook on Windows uses the list of every PST that names its calendar folder, also of one that is only
added to a profile. ContinuMail writes that name since 0.4.0. See **[Viewing category colours](VIEWING-CATEGORY-COLOURS.md)**.
