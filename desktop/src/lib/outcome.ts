// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

export interface IssueCount { code: string; origin: string; count: number }

/** What the engine says about a result, for both conversion directions. */
/** What Thunderbird knows of and this computer does not have. Folders and accounts are those whose content nobody knows. */
export interface UnavailableMail { messages: number; foldersUnknown: number; accountsUnknown: number;
  /** Mail that a local folder lists and its file does not have. It cannot be downloaded again. */
  lostLocally?: number }

export interface OutcomeInfo {
  outcome: string | null;
  issues: IssueCount[];
  /** Folders of this run that hold a result which was not published. */
  partials: string[];
  /** Folders that an earlier run left behind. */
  leftovers: string[];
  report?: string;
  /** Only true when the source is damaged (code 3), or when an output misses only mail that is not on this computer (code 4). */
  canAccept: boolean;
  /** The folders that the engine lets the user keep. */
  acceptable: string[];
  /** Null when the engine did not say. */
  unavailable: UnavailableMail | null;
  conversionErrors: number | null;
  /** The files the user chose to keep. They are still partial. */
  accepted: string[];
}

export const emptyOutcome: OutcomeInfo = {
  outcome: null, issues: [], partials: [], leftovers: [], canAccept: false, acceptable: [], unavailable: null, conversionErrors: null, accepted: [],
};

const strings = (value: unknown): string[] =>
  Array.isArray(value) ? value.filter((v): v is string => typeof v === "string" && v !== "") : [];

function readUnavailable(value: unknown): UnavailableMail | null {
  const v = (value ?? {}) as Record<string, unknown>;
  const { messages, foldersUnknown, accountsUnknown, lostLocally } = v;
  return typeof messages === "number" && typeof foldersUnknown === "number" && typeof accountsUnknown === "number"
    ? { messages, foldersUnknown, accountsUnknown, ...(typeof lostLocally === "number" && lostLocally > 0 ? { lostLocally } : {}) } : null;
}

/** Whether a mail server may still have what is missing. */
export function canDownload({ unavailable }: OutcomeInfo): boolean {
  return unavailable !== null && unavailable.messages + unavailable.foldersUnknown + unavailable.accountsUnknown > 0;
}

export function isMailMissing(info: OutcomeInfo): boolean {
  return canDownload(info) || (info.unavailable?.lostLocally ?? 0) > 0;
}

/** How many notes and journal entries of Outlook were left out. */
export function notesLeftOut({ issues }: OutcomeInfo): number {
  return issues.filter((i) => i.origin === "unsupported").reduce((sum, i) => sum + i.count, 0);
}

/** Reads the outcome fields of a terminal event. */
export function readOutcome(event: object): OutcomeInfo {
  const e = event as Record<string, unknown>;
  const issues = Array.isArray(e.issues) ? e.issues : [];
  return {
    ...emptyOutcome,
    outcome: typeof e.outcome === "string" ? e.outcome : null,
    issues: issues.filter((i): i is IssueCount =>
      typeof i?.code === "string" && typeof i.origin === "string" && typeof i.count === "number"),
    partials: strings(e.partials ?? [e.partial]),
    acceptable: strings(e.acceptablePartials),
    unavailable: readUnavailable(e.unavailable),
    conversionErrors: typeof e.conversionErrors === "number" ? e.conversionErrors : null,
    leftovers: strings(e.leftovers),
    report: typeof e.report === "string" ? e.report : undefined,
  };
}

/** Success needs an outcome that says so. A missing or unknown one is not success. */
export function resultPhase(eventType: string, info: OutcomeInfo): "done" | "incomplete" {
  return eventType === "done" && (info.outcome === "complete" || info.outcome === "complete-with-limitations")
    ? "done" : "incomplete";
}

/** After the user kept the result in one folder. It stays partial, and so does the list of what is missing. */
export function markAccepted<T extends OutcomeInfo>(info: T, folder: string, outputs: string[]): T {
  return { ...info, partials: info.partials.filter((p) => p !== folder), acceptable: info.acceptable.filter((p) => p !== folder), accepted: [...info.accepted, ...outputs] };
}

export function mayAccept(info: OutcomeInfo, exitCode: number | null): boolean {
  return (exitCode === 3 && info.outcome === "source-damaged" && info.partials.length > 0)
    || (exitCode === 4 && info.outcome === "incomplete" && info.acceptable.length > 0);
}

/** The folders that the user can keep now. */
export function keepable(info: OutcomeInfo): string[] {
  if (!info.canAccept) return [];
  return info.outcome === "source-damaged" ? info.partials : info.acceptable;
}

export function doneHeading(outcome: string | null, complete = "Conversion complete"): string {
  return outcome === "complete-with-limitations" ? "Converted with known limitations" : complete;
}

/** The engine saves the same report as .json and as readable text. */
export function textReport(path: string): string {
  return path.replace(/\.json$/, ".txt");
}

/** The way into Thunderbird that keeps the names of the folders. */
export const IMPORT_HELP =
  "To see it in Thunderbird, choose Tools > Import, Import from a Thunderbird profile, Choose a profile folder, and select this folder. " +
  "The mail gets an account of its own. Remove that account to undo it, and also before importing the same folder again.";

export const FOLLOW_UP_FILE = "Outlook follow-up.ics";

export const followUpHelp = (tasks: number) =>
  `${tasks === 1 ? "One follow-up flag is a task" : `${tasks} follow-up flags are tasks`} in "${FOLLOW_UP_FILE}". ` +
  "In Thunderbird, choose Tools > Import, Import from a file, Import Calendars, and put them in a new calendar. Delete that calendar to undo it.";

/** Folder names and paths are the only words of the user in a report. They are needed to find the folders. */
export const REPORT_NOTE = "The report contains folder names and the places of files on this computer. Check them before you share it.";

const ISSUES: Record<string, string> = {
  "additional-from": "Outlook shows only the first author of a mail. A reply goes to every author with an address, and all of them are stored and come back on export if the mail was not changed",
  "address-book-read-failed": "Address book could not be read and was left out",
  "additional-sender": "Outlook shows only the first of several senders of a mail. All of them are in the internet headers and come back on export if the sender was not changed",
  "address-changed": "Address differs from the source",
  "address-conflict": "Person has only a name, because the PST has two internet addresses for them",
  "address-list-partial": "Damaged list of recipients: not every address in it could be read",
  "address-not-in-source": "Person has only a name, because the PST has no internet address",
  "address-reconstruction-failed": "Internet address of a sender or recipient could not be read or found",
  "addressbook-file-missing": "Thunderbird lists an address book whose file is not in the profile, so its contacts are missing",
  "addressbook-ambiguous-account": "It is not certain which account an address book belongs to",
  "addressbook-not-in-profile": "Directory on a server has nothing in the profile and was not converted",
  "alarm-anchor-missing": "Reminder of a task has no date to count from. It is in a user-defined field",
  "alarm-parse-failed": "Reminder could not be read. It is in a user-defined field",
  "alarm-trigger-missing": "Reminder has no time. It is in a user-defined field",
  "alarms-truncated": "Item has several reminders. Outlook has one, so the others are in a user-defined field",
  "alternative-omitted": "Another version of the text was left out",
  "appointment-mapping-failed": "Appointment could not be converted",
  "appointment-unmappable": "Appointment could not be converted",
  "appointment-write-failed": "Appointment could not be written",
  "appointments-excluded": "Appointments were left out, as chosen",
  "attached-email-fallback": "An attached mail was kept as a file",
  "attached-state-not-shown": "Categories, follow-up flag, star, replied or forwarded mark of an attached mail do not show. A copy in a folder gets them, but the star only after Repair Folder, and never the dates of the flag",
  "attachment-data-missing": "Attachment has no content in the PST, and no link that leads to it",
  "attachment-data-omitted": "Content of an attachment could not be exported",
  "attachment-decode-failed": "Attachment could not be read",
  "attachment-link-not-openable": "Attachment is a link that the mail program does not open",
  "attachment-link-omitted": "Attachment has a file and also an address: the file was converted and the address was not",
  "attachment-method-unsupported": "Damaged object inside the text was left out",
  "attachment-omitted": "Attachment could not be read and was left out",
  "attachment-type-fallback": "Attachment type is invalid and was replaced by a general one",
  "attendee-duplicate-omitted": "Person who was listed twice in a meeting was left out once",
  "attendee-parse-failed": "Person in a meeting could not be read",
  "boundary-unclear": "It is not certain whether a new mail begins here",
  "calendar-ambiguous-account": "It is not certain which account a calendar belongs to",
  "calendar-attachment-inside": "File of an appointment or task is in the calendar file, but Thunderbird does not show it",
  "calendar-attachment-omitted": "File of an appointment or task is missing",
  "calendar-attachment-parse-failed": "Attachment of an appointment or task could not be read",
  "calendar-attachment-size-limit": "Attachment of an appointment or task is too large and was left out",
  "calendar-both-stores-ignored": "Calendar was found twice, and the second copy was not used",
  "calendar-characters-omitted": "Characters that a calendar file cannot hold are missing",
  "calendar-item-deleted-offline": "Appointment or task was deleted in Thunderbird while its server could not be reached. Thunderbird does not show it any more, so it was not converted",
  "calendar-color-kept": "Outlook gives a calendar a colour of its own. The one from Thunderbird is stored in the PST, but Outlook does not show it",
  "calendar-date-hidden": "Changed date that does not belong to the repeat pattern is missing",
  "calendar-day-derived": "Days of a whole-day item were worked out from its times, because the stored time zone does not fit",
  "calendar-day-unclear": "Whole-day appointment was exported with times, because its time zone does not say which days",
  "calendar-event-apart": "Parts of one Thunderbird event stay apart, because some were changed or deleted in Outlook",
  "calendar-id-repeated": "Item had the ID of another one and got a new ID",
  "calendar-item-damaged": "Item of a calendar or task folder is damaged in the PST and was left out",
  "calendar-item-unreadable": "Item of a calendar or task folder could not be read and was left out. The PST can be all right",
  "calendar-item-incomplete": "Part of an appointment is missing in the PST, such as the text or the files of one date of a series. The rest was exported",
  "calendar-item-times-wrong": "End of an appointment or task is before its start, so the end is missing",
  "calendar-item-without-start": "Appointment without a start time was left out",
  "calendar-local-link": "Attachment of an appointment or task is a link to a file on this computer. The path is in a user-defined field",
  "calendar-file-not-read": "The file of a calendar is missing, or on a drive or network that was not read, so the calendar is not in the PST. Connect the drive, or copy the calendar into a calendar on this computer in Thunderbird, and convert again",
  "calendar-nothing-stored": "Calendar has no entries on this computer. If it should have some, open it in Thunderbird, wait until they are shown, close Thunderbird and convert again",
  "calendar-file-moved": "Calendar file was not at its address in Thunderbird. The file with the same name in the profile was used. Check that it is the right one",
  "calendar-not-in-profile": "Calendar is not stored in the Thunderbird profile, so it is not in the PST. To include it, turn on Offline Support in its properties in Thunderbird and convert again",
  "calendar-organizer-missing": "Nothing says who called a meeting",
  "calendar-other-item-omitted": "Item of another kind in a calendar or task folder was not exported",
  "calendar-parameters-unreadable": "Details of appointments and tasks could not be read",
  "calendar-people-damaged": "List of people in a meeting is damaged. It does not say of everybody whether they have to come",
  "calendar-person-without-address": "Person in a meeting has no internet address",
  "calendar-object-not-openable": "Object of another program in an appointment or task is kept as a file, but Thunderbird cannot open it",
  "calendar-workbook-hidden": "Workbook from the text of an appointment or task. If Excel shows nothing, choose View > Unhide",
  "calendar-picture-hidden": "Thunderbird does not show a picture in the text of an appointment or task. The picture and its place are kept",
  "calendar-picture-omitted": "Picture in the text of an appointment or task is missing",
  "calendar-properties-unreadable": "Details of appointments and tasks could not be read",
  "calendar-reader-warning": "Calendar could not be read completely",
  "calendar-reminders-off": "Reminders of a calendar were turned off in Thunderbird. They are in the PST, and ring in Outlook unless you turned that off",
  "calendar-remote-link": "Attachment of an appointment or task is a link that Outlook does not open. The address is in a user-defined field",
  "calendar-part-not-shown": "Part of a calendar file is no appointment and no task. Thunderbird does not show it, so it was not converted",
  "calendar-time-without-zone": "Time near a clock change has no time zone, because Thunderbird would show it an hour wrong. It is right while this computer keeps its time zone",
  "calendar-hour-wrong": "Within the hour that comes twice when summer ends. Thunderbird shows the start or the end an hour wrong",
  "calendar-hour-later": "Later dates near a clock change. Thunderbird can be an hour off on those dates",
  "calendar-task-time-omitted": "Time of the day of a task that was changed in Outlook was left out, because it is not certain. Its days are there",
  "calendar-task-time-local": "Copied task no longer says its time zone. It has the hour that Outlook shows, as the time of this computer",
  "calendar-task-time-unclear": "Time of a task was left out, because the clock shows it twice on that day and the PST does not say which one it is. The day is there",
  "calendar-reminder-twice": "Reminder of a repeated task is in the hour that the clock shows twice. Thunderbird can remind an hour earlier or later on that date",
  "calendar-series-unreadable": "Only the first date of a series was exported, because its repeat pattern is damaged or unknown",
  "calendar-series-zone": "Only the first date of a series was exported, because its time zone cannot be written for all dates",
  "calendar-side-table-unreadable": "Reminders, people or repeats of a calendar could not be read",
  "calendar-store-read-failed": "Calendar could not be read and was left out",
  "calendar-task-regenerates": "Task comes again some days after it is finished. Only the current one was exported, because Thunderbird cannot repeat a task in this way",
  "calendar-text-converted": "Formatted text of an appointment or task was converted and can look different",
  "calendar-text-omitted": "Text of an appointment or task cannot be read and is missing",
  "calendar-text-other": "Outlook has a second, different text for an appointment or task. Only the one it shows was exported",
  "calendar-text-uncompared": "Formatted text of an appointment or task was converted, and a part of it may be missing",
  "calendar-text-uncertain": "Some letters in the text of an appointment or task may be wrong",
  "calendar-time-shortened": "Part of a second is missing in the times of an item",
  "calendar-value-internal": "Appointment or task has internal values that no program shows. They are kept in the calendar file",
  "calendar-value-kept": "Appointment or task has values that Thunderbird has no place for. They are kept in the calendar file, but not shown",
  "calendar-value-omitted": "Appointment or task has a value of a kind that could not be kept",
  "calendar-reminder-clock": "Reminder of later dates of a series comes at another hour around a clock change",
  "calendar-zone-unknown": "Time zone in a calendar file is unknown, so the time counts as the time of this computer, as in Thunderbird",
  "calendar-zone-omitted": "Time of an appointment is right, but its time zone is missing",
  "category-color-approximated": "Tag has a colour that Outlook does not have, so it got the nearest of Outlook's 25",
  "category-color-conflict": "Tags or categories with one name and different colours. Outlook shows them all in one colour",
  "category-name-may-differ": "Standard Thunderbird tags have their English names",
  "category-name-changed": "Name of a category has a comma or semicolon, where Outlook would divide it. It got a character that looks the same. The exact name is kept and comes back",
  "category-name-unsupported": "Name of a category has a control character, or is longer than 255 characters and begins like another one. Outlook cannot show it right",
  "category-name-shortened": "Name of a category has more than 255 characters, so Outlook shows only its start. The whole name is kept and comes back",
  "category-name-unverified": "The name of a tag was read from its key, because the Thunderbird settings do not have it",
  "category-omitted": "A category without a readable name was left out",
  "charset-guessed": "Character set was missing or wrong and was guessed",
  "charset-unsupported": "Text could not be read with its own character set",
  "contact-address-unresolved": "Address of a contact is only a name in Exchange, and the PST does not say the e-mail address",
  "contact-birthday-unreadable": "Birthday or anniversary is not a whole date. It is in a user-defined field",
  "contact-birthday-without-year": "Birthday or anniversary has no year, so Outlook shows 1604",
  "contact-day-unclear": "Birthday or anniversary can be one of two days, because of the time zone in which it was stored",
  "contact-file-omitted": "File attached to a contact or a group was left out, because Thunderbird has no place for it",
  "contact-form-outdated": "Contact was changed in Outlook. What was noted about the old value is kept beside the card",
  "contact-group-unnamed": "Contact group had no name and got one",
  "contact-group-unreadable": "Contact group could not be read",
  "contact-photo-encoding": "Photo of a contact could not be read. It is in a user-defined field",
  "contact-photo-external": "Photo of a contact is only a link. The link is in a user-defined field",
  "task-picture-not-shown": "Outlook does not show a picture in the text of a task. The file is with the task",
  "contact-photo-not-shown": "Photo of a contact is in a format that Outlook does not show. It was kept",
  "contact-photo-unknown": "Photo of a contact is in a format that Thunderbird may not show. It was kept",
  "contact-empty": "Empty contact was left out. It has no name, no address and no other value",
  "contact-read-failed": "Contact could not be read",
  "contact-unreadable": "Contact could not be read",
  "contact-values-not-used": "Values of Outlook beside a contact or a group belong to another one or are damaged, so they were not used",
  "contact-values-outdated": "Contact or group was changed in Thunderbird, so what Outlook had stored about the old value was not used",
  "contact-values-in-notes": "Contact got lines at the end of its note, with values that Thunderbird does not show. Outlook gets the note back as it was",
  "contact-values-internal": "Contact has internal values or control characters that no program shows. They are kept in the card",
  "contact-values-kept": "Contact has values that Thunderbird has no place for. They are kept in the card, but not shown",
  "contact-values-not-shown": "Contact has values that are in the card, but that Thunderbird does not show",
  "contact-values-omitted": "Contact has a value of a kind that could not be kept",
  "content-type-malformed": "Type of a part of a mail is not written as it must be. The nearest type is used, and the old one comes back where that is safe",
  "cache-folder": "The chosen folder is the cache of Thunderbird, which has no mail",
  "content-changed": "Content differs from the source",
  "content-id-omitted": "Internal ID of an attachment differs from the source",
  "content-location-omitted": "Internal address of an attachment differs from the source",
  "custom-mail-location": "Thunderbird keeps mail in a folder outside the profile, which could not be read",
  "date-out-of-range": "Date is before 1601 and cannot be stored",
  "date-unreadable": "Date of a mail could not be read",
  "control-characters-hidden": "NUL or other control characters are kept out of sight in Outlook",
  "date-zone-uncertain": "Date of a mail has no certain time zone, so its time can be wrong by some hours",
  "deleted-mail-excluded": "Deleted mail was left out",
  "deleted-mail-holds-more": "Deleted mail was kept, because another mail can be in it",
  "deleted-mail-kept": "Deleted mail was kept",
  "delivery-date-differs": "Mail has a second time of delivery, kept only in its internet headers",
  "delivery-time-invalid": "Time of delivery could not be read",
  "detached-file-added": "A file that was saved outside the mail is in the mail again",
  "duplicate-folder-skipped": "Folder that the PST lists twice was exported once",
  "duplicate-target-folder-path": "Two folders have the same name in the target",
  "embedded-depth-limit": "Attached mail inside too many other mails was left out",
  "embedded-item-partial": "Attached Outlook item, such as a note, was only partly exported",
  "embedded-message-omitted": "Attached mail could not be read and was left out",
  "empty-folder-file-missing": "Mail file of a folder is missing. Thunderbird lists no mail in it, so it is an empty folder in the PST",
  "empty-folders-omitted": "Empty folders were left out. The option for empty folders keeps them",
  "event-cancelled": "Appointment was cancelled, so its title now begins with \"Canceled:\", as in Outlook, and its reminder is off, as in Thunderbird. An export to Thunderbird gives the old title back",
  "event-end-clamped": "Appointment ends before it starts, so its end was set to its start",
  "event-fixed-utc": "Time zone of an appointment is not known, so its time was stored without one and the zone is in a user-defined field",
  "event-floating-time": "Appointment had no time zone, so it got the one of this computer and shows the same time here",
  "event-id-missing": "Appointment that names no calendar was left out",
  "event-misgrouped-override": "Changed date of a repeated appointment could not be placed in it, so it became an appointment of its own",
  "event-orphan-override": "Changed date whose repeated appointment is missing became an appointment of its own",
  "event-read-failed": "Appointment could not be read",
  "event-start-substituted": "Appointment has no start, so another date was used",
  "event-without-dates": "Every date of a repeated item was deleted, so nothing was left to convert",
  "events-table-unreadable": "Appointments of a calendar could not be read",
  "export-path-too-long": "Path of the export is too long for Thunderbird on Windows. Move the folder to a shorter place, such as C:\\Mail, before you import it",
  "folder-count-mismatch": "Folder says that it has more or fewer mails than were found",
  "folder-count-recovered": "Number of mails in a folder was wrong, and the mails themselves were counted",
  "folder-count-unreadable": "Number of mails in a folder could not be read",
  "folder-depth-limit": "Folders inside too many other folders were left out",
  "folder-index-missing": "The index of a folder is not there. Stars, tags and read marks of its mail are only in that file, so they are not known",
  "attachment-list-missing": "The list of attachments of some mails is gone from the PST",
  "recipient-list-missing": "The list of recipients of some mails is gone from the PST",
  "folder-outside-outlook": "Some folders lie outside the ones that Outlook shows. They came along too",
  "folder-name-after-opening": "Thunderbird shows the real name of some folders once they have been opened",
  "folder-name-may-differ": "Thunderbird may show another name for a folder",
  "folder-name-recovered": "The index of a folder was missing, and its name was taken from the earlier export",
  "folder-name-unreadable": "Name of a folder could not be read",
  "folder-name-unverified": "The index of a folder was missing, so its real name is not known",
  "folder-list-missing": "The index of this folder of the mail server is not there. Only it says how much mail the server has, so some may be missing here",
  "folder-not-opened": "Thunderbird has never opened this folder of the mail server. It may have mail that is not on this computer",
  "folder-path-too-long": "Folder lay too deep for Thunderbird on Windows and was put beside the folder it was in",
  "folder-renamed": "Mail outside every folder was given a folder of its own",
  "folder-type-unreadable": "Type of a folder could not be read. Its mail was exported",
  "folder-unreadable": "Folder could not be read",
  "follow-up-file-unread": "Follow-up flags of an earlier export could not be given back to their mail",
  "follow-up-not-used": "Follow-up flags of an earlier export are not in the Thunderbird calendar, or their mail was not found",
  "follow-up-omitted": "Dates, reminder, text or colour of a flag are not shown with the mail",
  "follow-up-star-differs": "A flag was finished or opened again in the Thunderbird calendar, which differs from the star",
  "follow-up-time-omitted": "Outlook shows only the day of a flag. Its time of day is kept in the PST for the way back",
  "follow-up-unmatched": "Tasks made from follow-up flags stayed tasks, because their mail or the task itself was changed",
  "foreign-file": "File of yours beside the mail, such as a zip or a text, is no mail and was left out",
  "forwarded-mark-hidden": "Mail was answered and forwarded. Outlook shows only the answer, and both are stored",
  "gmail-labels-unverified": "Gmail labels that may be Gmail's own, or whose exact name is not certain, were kept as categories",
  "gmail-language-unknown": "Gmail labels could not be understood for certain, so read state, stars, drafts or labels may be missing",
  "group-checksum-mismatch": "The two member lists of a contact group did not agree. The one with the addresses was used",
  "group-in-group": "Contact group in another group was replaced by its members, because the inner group could not be linked",
  "group-link-broken": "Card that stood for a list in another list fits none of them now, because one was changed or left out. Its name and address stay a member",
  "group-link-card": "Contact group in another group is linked by an extra card with its name. Keep the name and description of that list, or the link breaks",
  "group-link-lost": "Mailing list in another list could not stay linked. Its members or its card stand in its place",
  "group-link-removed": "Card that stood for a list in another list was deleted or taken out in Thunderbird, so the outer group lost the inner one",
  "group-member-missing": "Member of a mailing list could not be read and is missing from the group",
  "group-member-own-card": "Member of a contact group was no contact of the folder and got a card of its own",
  "group-member-twice": "Member was in a contact group more than once and is now in it once",
  "group-member-unresolved": "Member of a contact group has no e-mail address that could be found",
  "group-name-changed": "Name of a contact group has a small change, such as a comma for a semicolon, so that Thunderbird finds the list when you write to it",
  "group-name-cut": "Name of a contact group was too long for Thunderbird and is cut at the end",
  "group-name-numbered": "Contact group got a number after its name, because Thunderbird would send its mail to another list or person of the same name",
  "group-notes-changed": "Notes of a contact group have a small change, such as one line for several or a comma for a semicolon, so that Thunderbird finds the list when you write to it",
  "group-notes-cut": "Notes of a contact group were too long for Thunderbird and are cut at the end",
  "group-values-internal": "Contact group has internal values or control characters that no program shows. They are kept",
  "group-values-kept": "Contact group has values that Thunderbird has no place for. They are kept, but not shown",
  "header-size-limit": "A header field is too large and was left out",
  "header-write-failed": "A header field could not be written",
  "html-codepage-unsupported": "Text names an unknown character set",
  "html-decoding-fallback": "Text could not be read with its own character set",
  "inline-picture-not-shown": "A picture in the text is in the mail, but the other program does not show it in its place, or shows another one there",
  "invalid-folder-name": "Name of a folder, an address book or a calendar was changed, because it has characters that Outlook cannot have. The exact name is kept and comes back, unless folders were put together or the index of the folder is missing",
  "item-class-unsupported": "Item type is not supported and was left out",
  "mail-taken-from-other-folder": "Mail that a folder lists and does not have was taken from another folder of the account. The mail server gave both the same ID, and the size is the same",
  "text-behind-end": "Text stands behind the end of a mail, where Outlook and Thunderbird do not show it. It is kept in the PST",
  "mail-holds-more": "Another mail is in the text of this one, because the line between them is damaged",
  "removed-account-mail-not-here": "An old folder of an account that was removed from Thunderbird lists mail that is not on this computer. It is not in the PST. The text report names the folder",
  "removed-account-folder-not-here": "An old folder of an account that was removed from Thunderbird has no mail on this computer. The text report names the folder",
  "mail-not-on-this-computer": "Thunderbird lists mail that is not in the file on this computer, so it was not converted. Mail of a mail server can be downloaded again. Mail of a local folder cannot, so look for that folder in a backup",
  "series-zone-differs": "Outlook shows some dates of a repeated appointment at another time. Windows has other rules for its time zone, or the clock changes within its first date",
  "series-dates-unchecked": "The dates of a repeated appointment or task could not be compared with Thunderbird. Look at them in Outlook",
  "item-value-missing": "Part of an appointment, task or contact is missing from the PST, or is not the same there",
  "mailbox-start-damaged": "The start of a mail file is damaged. The mail after it was converted. What could not be read is listed too, and mail that was there before the damage may be missing",
  "mailbox-read-failed": "Mail file could not be read. If Thunderbird is open, close it and convert again",
  "maildir-file-not-read": "File in a Maildir folder that is not where a mail belongs. It was not converted",
  "meeting-mail-changed": "Meeting invitations and answers were converted as ordinary mail with a calendar file",
  "meeting-reader-unknown": "An invitation does not say who got it. Outlook shows it without the buttons for an answer",
  "message-codepage-invalid": "Character set of a mail is not valid",
  "message-parse-failed": "Message could not be read",
  "message-preflight-failed": "Message could not be written",
  "message-read-failed": "Message could not be read",
  "message-size-limit": "Message is too large and was left out",
  "message-unreadable": "Message could not be read",
  "metadata-files-skipped": "Files that hold no mail were not read",
  "mirror-folder-collision": "Two folders have the same name, so one got a number",
  "mirror-folder-renamed": "Name of a folder cannot be used in Outlook, so it was changed",
  "msf-missing": "Index of a folder is missing, so read state, stars and tags may be missing",
  "msf-read-failed": "Index of a folder could not be read, so read state, stars and tags may be missing",
  "notes-left-out": "Note or journal entry of Outlook. Thunderbird has no place for it, so it was left out",
  "non-mail-folder-excluded": "Folder has items of an unknown kind. They were not exported",
  "not-mbox": "File in a mail folder does not look like mail and was left out",
  "object-not-openable": "Object of another program in the text is kept as a file, but Thunderbird cannot open it",
  "occurrence-separate": "Changed date of a repeated appointment became an appointment of its own",
  "original-damaged": "Kept original of a mail is damaged in the PST. The mail was made from what Outlook shows",
  "original-format-not-used": "Copy of the mail in Outlook's own format was not used, and the mail was converted as it is now",
  "original-format-omitted": "Original of a formatted mail could not be kept for the way back to Outlook",
  "original-not-kept": "Mail whose original bytes could not be kept. It comes back in another form",
  "orphan-msf": "Index of a folder was found without its mail file. It holds no mail",
  "outlook-values-not-used": "Mail has values that only Outlook has a place for, but it was changed since the export or the key of the export is missing. They were kept as text among the internet headers",
  "outlook-values-omitted": "Mail has values that only Outlook has a place for, such as voting buttons or fields of your own. Some of them could not be exported",
  "output-cleanup-failed": "Unfinished files could not be deleted",
  "part-added": "Converted mail has a part that is not in the source",
  "part-fields-omitted": "Details of a file or text in a mail, such as its description or date, were not converted",
  "part-omitted": "Part of a mail was not converted",
  "person-name-cut": "The end of a very long name of a person is missing",
  "person-name-shortened": "Name of a person has more than 4,088 characters, and Outlook crashes at those. It shows the start, and the internet headers have all of it",
  "possible-copy-elsewhere": "Mail that is missing in a folder may be in another folder of the account. Nothing proves that it is the same mail, so it counts as missing",
  "profile-account-not-on-this-computer": "Thunderbird has an account whose mail was not found on this computer. If it is on a drive or network that is not connected, connect it and convert again",
  "profile-addressbook-file-missing": "Thunderbird lists an address book whose file is not in the profile, so its contacts are missing",
  "profile-addressbook-ambiguous-account": "It is not certain which account an address book belongs to",
  "profile-addressbook-not-in-profile": "Directory on a server has nothing in the profile and was not converted",
  "profile-calendar-ambiguous-account": "It is not certain which account a calendar belongs to",
  "profile-calendar-both-stores-ignored": "Calendar was found twice, and the second copy was not used",
  "profile-calendar-file-not-read": "The file of a calendar is missing, or on a drive or network that was not read, so the calendar is not in the PST. Connect the drive, or copy the calendar into a calendar on this computer in Thunderbird, and convert again",
  "profile-calendar-nothing-stored": "Calendar has no entries on this computer. If it should have some, open it in Thunderbird, wait until they are shown, close Thunderbird and convert again",
  "profile-calendar-file-moved": "Calendar file was not at its address in Thunderbird. The file with the same name in the profile was used. Check that it is the right one",
  "profile-calendar-not-in-profile": "Calendar is not stored in the Thunderbird profile, so it is not in the PST. To include it, turn on Offline Support in its properties in Thunderbird and convert again",
  "profile-calendar-reader-warning": "Calendar could not be read completely",
  "profile-calendar-store-read-failed": "Calendar could not be read and was left out. Close Thunderbird and other programs that use it, and convert again",
  "profile-calendar-reminders-off": "Reminders of a calendar were turned off in Thunderbird. They are in the PST, and ring in Outlook unless you turned that off",
  "profile-custom-mail-location": "Thunderbird keeps mail in a folder outside the profile, which could not be read",
  "profile-duplicate-target-folder-path": "Two folders have the same name in the target",
  "profile-folder-name-may-differ": "Thunderbird may show another name for a folder",
  "profile-folder-name-recovered": "The index of a folder was missing, and its name was taken from the earlier export",
  "profile-folder-name-unverified": "The index of a folder was missing, so its real name is not known",
  "profile-invalid-folder-name": "Name of a folder was changed, because it has characters that Outlook cannot have. The exact name is kept and comes back, unless folders were put together or the index of the folder is missing",
  "profile-foreign-file": "File of yours beside the mail, such as a zip or a text, is no mail and was left out",
  "profile-not-mbox": "A whole file in a mail folder was left out, because no mail was found in it. If it is a mail folder, all of its mail is missing",
  "profile-orphan-msf": "Mail file of a folder is missing, and its index does not say whether it had mail. If it is elsewhere, its mail was not converted",
  "output-split-for-drive": "The drive cannot hold files of 4 GB, so a larger PST is split into parts",
  "profile-account-folder-shared": "More than one account of Thunderbird uses the same folder. Its mail is converted once, without the address of one of them",
  "profile-folder-read-once": "A link leads to a folder that is in the list already. Its mail is converted once",
  "profile-place-file-unreadable": "A file beside the mail of an account could not be opened, so nobody can tell whether it is mail. Close the program that uses it and scan again",
  "profile-place-files-left-out": "Beside the mail of an account are other files. They do not look like mail of Thunderbird, so they were left out",
  "profile-removed-account-folder": "The settings name the folder of an account that Thunderbird does not show anymore. To convert old mail in it, choose that folder itself",
  "profile-settings-damaged": "A part of the settings of the profile is damaged. If Thunderbird keeps mail in another place, that mail may be missing",
  "profile-settings-missing": "The settings of the profile are missing or name no account. If Thunderbird keeps mail in another place, that mail is missing",
  "profile-settings-unreadable": "The settings of the profile could not be read. If Thunderbird keeps mail in another place, that mail is missing. Close Thunderbird and scan again",
  "profile-symlink-skipped": "Link to a folder leads to a place that cannot be opened. If it is on a drive or network that is not connected, connect it and convert again",
  "profile-unexpected-file-in-store-root": "File that belongs to no account was not read",
  "profile-unexpected-subdirectory": "Folder that is not a mail folder of Thunderbird was not read",
  "profile-unreadable": "File or folder of the profile could not be read and was left out",
  "profile-unregistered-calendar": "Thunderbird no longer lists a calendar. It was converted",
  "property-unreadable": "Part of the data of a mail could not be read",
  "protected-mail-changed": "Signed or encrypted mail was converted as ordinary mail, so its protection no longer works as before",
  "publish-retry": "Windows blocked the finished files for a moment, and it was tried again",
  "read-state-missing": "Nothing says whether some mail was read. It is unread, as in Thunderbird",
  "readback-mismatch": "The finished file does not match the source",
  "receipt-state-unknown": "The PST does not say whether a request for a read receipt was answered",
  "recipient-address-inferred": "Outlook had not looked up the address of a recipient. It was exported as it was typed",
  "recipient-row-omitted": "Recipient could not be read",
  "recipient-type-unsupported": "Recipient who is neither To, Cc nor Bcc is only in a header field of the mail",
  "recurrence-cut-short": "Outlook has no such repeat pattern, and later dates of the repeated item are missing",
  "recurrence-end-added": "Outlook has no such repeat pattern, so the repeated item ends after many years",
  "recurrence-parse-failed": "Repeats of an appointment could not be read",
  "recurrence-split": "Outlook has no such repeat pattern, or cannot show so many changed dates in one series, so the item became several with the same dates",
  "reminder-after-start": "Reminder comes after the start. Outlook can only repeat it at the start",
  "reminder-at-fixed-time": "Reminder with a fixed date is only on one date of the repeated item, or in a field",
  "reminder-clock-change": "Reminder of a series comes at another time in Outlook on dates after the clock changes",
  "reminder-not-shown": "Thunderbird will not show a reminder of a mail, because the dates of its task are more than a month away from it",
  "reply-address-omitted": "Reply-To address is not valid and was left out",
  "reply-entries-invalid": "Reply-To address could not be read",
  "reply-header-invalid": "Reply-To address could not be read",
  "reply-name-undecodable": "Name in a Reply-To address could not be read. The address was kept",
  "rtf-body-converted": "Some formatting of Outlook's own text format could not be kept",
  "rtf-body-omitted": "Formatted text could not be read",
  "rtf-checksum-mismatch": "Formatted text is damaged. What could be read was converted",
  "rtf-length-mismatch": "Formatted text is cut off. What could be read was converted",
  "rtf-out-of-date": "Mail holds several texts that differ. The one that Outlook shows was converted",
  "saved-search-changed": "A saved search could not be restored with its current settings and folders",
  "outlook-search-not-exported": "An Outlook search folder could not be transferred to Thunderbird",
  "saved-search-junk-moved": "A saved search will show less, because junk mail was moved to another folder by choice",
  "saved-search-not-restorable": "Saved search is stored in the PST, but it uses a folder or tag that is not in this PST, so an export cannot restore it. Convert all its folders into one PST that is not split, or leave saved searches out",
  "saved-search-kept": "Saved search preserved in the PST. Outlook cannot run it with the same results",
  "saved-searches-excluded": "Saved searches excluded by choice",
  "saved-search-not-converted": "Saved search was left out. The mail that it shows is in other folders",
  "seconds-rounded": "Repeated appointment has times with seconds. Outlook only has minutes, so the exact times are in fields",
  "sender-omitted": "Sender could not be kept",
  "server-keyword-omitted": "A mark of a mail server, which Thunderbird does not show, was left out",
  "shared-content-limit": "Mail with the same content nested many times was exported only in part",
  "smime-entity-count": "Signed or encrypted mail has no usable original, so the copy that Outlook made was exported",
  "smime-entity-unreadable": "Original of a signed or encrypted mail could not be read, so the copy that Outlook made was exported",
  "smime-entity-unrecognized": "Original of a signed or encrypted mail is of an unknown kind, so the copy that Outlook made was exported",
  "smime-headers-ignored": "Headers inside a signed or encrypted mail that belong outside it were not used. The mail itself is unchanged",
  "smime-signed-invalid": "Signed mail is damaged. The copy that Outlook made was exported, with the original as an attachment",
  "smime-text-changed": "Text of some signed or encrypted mail is not the one that was protected. The current text was exported, with the protected mail as an attachment",
  "source-data-damaged": "Text or a file is cut off or damaged in the source. What could be read was converted",
  "source-changed": "A folder changed after the scan. The PST has what was in it when it was read",
  "source-changed-while-read": "Another program made a folder smaller while it was read. Close Thunderbird and convert again",
  "source-lost-mail": "A folder has fewer messages than when it was scanned. Close Thunderbird and scan again",
  "source-without-mail": "No mail was found in this file",
  "invitation-near-clock-change": "Invitation to a meeting near a clock change. After you accept it, Thunderbird can show the meeting an hour wrong. The time in the text of the mail is right",
  "meeting-values-kept": "Outlook has more about a meeting message than Thunderbird can show, such as an earlier time. It is kept in the message and comes back in a PST",
  "sender-line-kept": "Mail headers name another sender than Outlook. The mail has the sender of Outlook, and the old line is kept under another name",
  "special-item-partial": "Meeting, receipt or other special item was only partly converted",
  "staging-cleanup-failed": "Temporary mail files may still be on this computer",
  "state-unassigned": "Thunderbird's index does not say which mail its read state, star and tags belong to",
  "stored-value-unverified": "Outlook and the original mail headers disagree",
  "subfolders-unreadable": "Folders in a folder could not be read",
  "subject-encoding-inferred": "Characters in a subject were damaged and were repaired by a guess",
  "account-folder-shared": "More than one account of Thunderbird uses the same folder. Its mail is converted once, without the address of one of them",
  "folder-read-once": "A link leads to a folder that is in the list already. Its mail is converted once",
  "place-file-unreadable": "A file beside the mail of an account could not be opened, so nobody can tell whether it is mail. Close the program that uses it and scan again",
  "place-files-left-out": "Beside the mail of an account are other files. They do not look like mail of Thunderbird, so they were left out",
  "removed-account-folder": "The settings name the folder of an account that Thunderbird does not show anymore. To convert old mail in it, choose that folder itself",
  "settings-damaged": "A part of the settings of the profile is damaged. If Thunderbird keeps mail in another place, that mail may be missing",
  "settings-missing": "The settings of the profile are missing or name no account. If Thunderbird keeps mail in another place, that mail is missing",
  "settings-unreadable": "The settings of the profile could not be read. If Thunderbird keeps mail in another place, that mail is missing. Close Thunderbird and scan again",
  "symlink-skipped": "Link to another folder could not be followed",
  "subject-shown-shortened": "Outlook shows only the first 253 characters of a very long subject. All of it is stored",
  "reply-addresses-shortened": "Mail that asks for a reply to very many people, about 80 or more. A reply in Outlook goes to the first of them. The internet headers have them all",
  "reply-addresses-lost": "Mail that asks for a reply to very many people, about 80 or more. Outlook has only the first of them",
  "tag-table-invalid": "File with the tag colours could not be read. All tags kept their names",
  "tag-without-colour": "Categories without a colour are shown in grey",
  "task-cancelled": "Task was cancelled. Outlook has no such state, so it is deferred and a user-defined field says it",
  "task-completed-recurrence": "Repeated task that is finished and has no end, or more than 100 dates, became a single finished task. Its rule is in a field",
  "task-id-missing": "Task that names no calendar was left out",
  "task-mapping-failed": "Task could not be converted",
  "task-misgrouped-override": "Changed date of a repeated task could not be placed in it, so it became a task of its own",
  "task-orphan-override": "Changed date whose repeated task is missing became a task of its own",
  "task-read-failed": "Task could not be read",
  "task-recurrence-anchor-missing": "Repeated task has no date and became a single task. Its rule is in a field",
  "task-recurrence-parse-failed": "Repeats of a task could not be read, so it became a single task",
  "task-unmappable": "Task could not be converted",
  "task-write-failed": "Task could not be written",
  "tasks-excluded": "Tasks were left out, as chosen",
  "tasks-table-unreadable": "Tasks of a calendar could not be read",
  "text-tabs-omitted": "Mail has so many tabs that its HTML shows each one as a space",
  "timezone-unresolved": "Time zone of an appointment is not known",
  "transport-address-invalid": "Address in the internet headers could not be read",
  "transport-headers-omitted": "Lines of the stored internet headers that are no headers were left out",
  "unescaped-from-line": "A line of text that begins with \"From \" was kept as text",
  "unexpected-file-in-store-root": "File that belongs to no account was not read",
  "unexpected-subdirectory": "Folder that is not a mail folder of Thunderbird was not read",
  "unindexed-mail-kept": "Mail that Thunderbird's index does not list was kept",
  "unreadable": "File or folder could not be read and was left out",
  "unregistered-calendar": "Thunderbird no longer lists a calendar. It was converted",
  "unused-categories-omitted": "Coloured Thunderbird tags that no converted item uses were left out. The option to list all tags keeps them",
  "values-in-user-fields": "Outlook has no field for some values. They are in user-defined fields, under All Fields",
  "vcard-identity-fallback": "Contact card has no name, so the name in the index of the address book was used",
  "vcard-parse-fallback": "Contact card could not be read, so the index of the address book was used",
  "warnings-suppressed": "A message has more warnings than the report lists",
  "workbook-window-hidden": "Workbook from the text of a mail. If Excel shows nothing, choose View > Unhide",
};

/** The same code, where only this kind is an accepted limit. */
const LIMITS: Record<string, string> = {
  "attachment-link-not-openable": "Attachment is a link that Thunderbird does not open. Its name and address are in the mail",
  "reminder-clock-change": "Reminder of a series comes at another time in Outlook on dates after the clock changes, more than 20 years from now",
  "reminder-not-shown": "The time of a reminder of a mail has passed, or comes within a day, so Thunderbird may not show it",
};

/** An issue code in words. Unknown codes are shown as written, so a new one is never hidden. */
export function describeIssue(code: string, origin?: string): string {
  const words = code.replace(/-/g, " ");
  return (origin === "destination" ? LIMITS[code] : undefined) ?? ISSUES[code] ?? words.charAt(0).toUpperCase() + words.slice(1);
}
