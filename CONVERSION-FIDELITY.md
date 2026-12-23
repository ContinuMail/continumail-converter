# Conversion fidelity between Thunderbird and Outlook

## Outlook PST to Thunderbird MBOX

The v0.4.0 development build exports mail from Unicode PST files. It reconstructs MIME from MAPI properties and available transport headers. The Windows app and CLI use the same exporter.

| PST data | Thunderbird output | Limits |
| --- | --- | --- |
| Mail folders | One mbox per populated folder with nested `.sbd` directories | Empty folders are optional. Each selected folder retains its own copies. |
| Read state and last action | Read, replied and forwarded bits in `X-Mozilla-Status` | The last recorded action cannot reconstruct a full action history. Mail that this converter marked as both replied and forwarded keeps both. |
| Follow-up flag | The marked bit, which is a star | A completed flag, or one with dates, a reminder, another colour or its own text, is more than a star. The rest is reported and the output is withheld. |
| Categories | Sanitized keywords in `X-Mozilla-Keys` | Tag names and colours may need configuration in Thunderbird. |
| Internet headers | All stored headers in their original order | BCC, MIME structure and `X-Mozilla-*` state are never taken from stored headers. If a stored header disagrees with the PST, the PST wins. |
| Importance and sensitivity | `Importance`, `X-Priority` and `Sensitivity` | Nothing is written for normal importance. |
| Read receipt request, expiry and draft state | `Disposition-Notification-To`, `Expires` and `X-Mozilla-Draft-Info` | Stored headers with the same meaning are kept as they are. |
| Sender and recipients | From, Sender, To, CC, BCC and Reply-To | Directory-only Exchange addresses may be unavailable offline. If a stored author or sender disagrees with the PST, the PST is used and the output is withheld. |
| Submission and delivery times | Date, Received and Delivery-Date | A distinct MAPI delivery time can supply Delivery-Date when transport timestamps are unavailable. |
| Conversation identifiers | Message-ID, In-Reply-To and References | Thread grouping depends on the client and available IDs. |
| Message body and files | Plain text, HTML, attachments and inline resources. Mail from this converter gets its original parts back, unless it was edited in Outlook | RTF-only bodies are converted and formatting may differ. Attached emails are kept. Attached contacts, appointments and tasks keep only their title, text and attachments. A damaged attachment is left out with a warning. |

The exporter also writes `X-Mozilla-Status2` with a zero value. Thunderbird generates its own folder indexes from the mailboxes. ContinuMail does not write Mork databases or modify a running profile. Contacts, calendars and tasks are outside the reverse export scope.

## Thunderbird and MBOX to Outlook PST

The following tables describe conversion into PST. Thunderbird profile conversion reads Mork metadata from `.msf` indexes where available.

**Status column:** `Converted` = full fidelity · `Partial` = comes across but approximated/optional (see Notes) · `Planned` = not yet, a deferred follow-up · `Not conv.` = not converted, Notes says why.

> **Mail flag/tag fidelity needs a Thunderbird _profile_.** Pointed at a full profile, the converter reads each folder's `.msf` index for authoritative read/unread, replied/forwarded, starred, junk and tag state. From a bare **mbox** file, those are recovered only where inline `X-Mozilla-Status` headers exist. Calendar, Contacts and Tasks always come from the profile's own stores.

<!--
  EDITING THIS FILE (hand-maintained — no generator is committed):
  * The tables are fenced box-drawing grids; every character INSIDE a box must be single-width.
    No emoji, CJK or other double-width glyphs in any cell — they wobble the borders.
  * The Status column is text-only: Converted / Partial / Planned / Not conv.
  * To edit: pad each cell to its column width, and redraw the ├─┼─┤ separators to match if a
    column widens. Columns align by character count. Keep it user-facing — no PR numbers,
    issue IDs or branch names anywhere in the doc.
-->

---

## ✉️ Mail

_Thunderbird messages → PST mail items_

**Status:** Full fidelity. `.msf` enrichment supplies authoritative read/flag/tag state when a profile is used.

```
┌─────────────────────────┬───────────────────────────┬───────────┬─────────────────────────────┬───────────────────────────────────────┐
│ Source field            │ Goes to                   │ Status    │ Notes / Why                 │ MAPI property                         │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Subject                 │ Subject                   │ Converted │                             │ PidTagSubject                         │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ From / To / Cc / Bcc    │ Author + recipients       │ Converted │ 2nd author: headers only    │ PidTagSentRepresentingEmailAddress    │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Sender                  │ Sent on behalf of         │ Converted │                             │ PidTagSenderEmailAddress              │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Reply-To                │ Reply recipients          │ Converted │                             │ PidTagReplyRecipientEntries           │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Date sent / received    │ Sent & received time      │ Converted │ Never invented              │ PidTagClientSubmitTime, DeliveryTime  │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ HTML body               │ HTML body                 │ Converted │ Several parts: joined       │ PidTagHtml                            │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Plain-text body         │ Plain-text body           │ Converted │ None added to HTML mail     │ PidTagBody                            │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Attachments             │ Attachments               │ Converted │ Empty files are kept too    │ (attachment table)                    │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Pictures in the text    │ Pictures in the text      │ Converted │ Unused ones stay visible    │ PidTagAttachFlags                     │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Message-ID / References │ Threading + conversation  │ Converted │                             │ PidTagInternetMessageId               │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Internet headers        │ Internet headers view     │ Converted │ Without X-Mozilla-* lines   │ PidTagTransportMessageHeaders         │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Read / unread           │ Read state                │ Converted │ From .msf or headers        │ PidTagMessageFlags                    │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Replied / forwarded     │ Reply / forward icons     │ Converted │ Both: reply icon shown      │ PidTagLastVerbExecuted                │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Flagged / starred       │ Follow-up flag            │ Converted │ Not in the To-Do list       │ PidTagFlagStatus                      │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Importance / priority   │ Importance                │ Converted │                             │ PidTagImportance                      │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Sensitivity             │ Sensitivity               │ Converted │                             │ PidTagSensitivity                     │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Receipt request, expiry │ Receipt request, expiry   │ Converted │                             │ PidTagReadReceiptRequested            │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Draft                   │ Unsent message            │ Converted │                             │ PidTagMessageFlags                    │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Tags / labels           │ Categories                │ Converted │ Names from prefs.js         │ PidNameKeywords                       │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Junk status             │ Junk category / folder    │ Converted │ Configurable                │ PidNameKeywords / folder              │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Expunged messages       │ (optionally dropped)      │ Partial   │ Dropped if configured       │ —                                     │
├─────────────────────────┼───────────────────────────┼───────────┼─────────────────────────────┼───────────────────────────────────────┤
│ Folder structure        │ PST folder tree           │ Converted │ mirror or flatten           │ (folder hierarchy)                    │
└─────────────────────────┴───────────────────────────┴───────────┴─────────────────────────────┴───────────────────────────────────────┘
```

---

## 📅 Calendar

_Thunderbird events → PST appointments_

**Status:** Full fidelity for core fields, recurrence + exceptions, time zones, attendees and attachments. Online-meeting join links and item relations are preserved in the body (no native Outlook slot exists for them).

```
┌─────────────────────────────┬───────────────────────────────┬───────────┬────────────────────────────────────┬───────────────────────────────────┐
│ Source field                │ Goes to                       │ Status    │ Notes / Why                        │ MAPI property                     │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Title                       │ Appointment subject           │ Converted │                                    │ PidTagSubject                     │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Start / end + time zone     │ Start & end, with time zone   │ Converted │ Time zone preserved                │ AppointmentStartWhole/EndWhole    │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ All-day flag                │ Shown as all-day event        │ Converted │ Local-midnight start/end           │ AppointmentSubType                │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Priority                    │ Importance                    │ Converted │                                    │ PidTagImportance                  │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Privacy / class             │ Sensitivity + private flag    │ Converted │                                    │ PidTagSensitivity + PidLidPrivate │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Free / busy status          │ Show-as free/busy/tentative   │ Converted │                                    │ PidLidBusyStatus                  │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Description                 │ Body (plain + HTML)           │ Partial   │ Plain text derived from HTML       │ PidTagBody (+PidTagHtml)          │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Location                    │ Location                      │ Converted │ Plain text                         │ PidLidLocation                    │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Categories                  │ Categories                    │ Converted │                                    │ PidNameKeywords                   │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Reminders (alarms)          │ Reminder + lead time          │ Partial   │ After-start alarm dropped + warn   │ PidLidReminderSet + Delta         │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Attendees + responses       │ Meeting recipients + tracking │ Converted │ ROLE + PARTSTAT preserved          │ recipients / ResponseStatus       │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Recurrence (RRULE) + exc.   │ Recurring series + exceptions │ Converted │ EXDATE + modified occurrences      │ PidLidAppointmentRecur            │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Event attachments           │ PST attachments               │ Converted │ Inline embedded; links in body     │ (attachment table)                │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Teams / Google Meet link    │ Join link in the body         │ Partial   │ Classic Outlook has no Join button │ PidTagBody (+PidTagHtml)          │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Meeting identity (GOID)     │ Meeting global object id      │ Converted │ Exchange/M365-cached events only   │ PidLidGlobalObjectId              │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ Item relations (RELATED-TO) │ Preserved note in body        │ Partial   │ No native Outlook relation slot    │ PidTagBody                        │
├─────────────────────────────┼───────────────────────────────┼───────────┼────────────────────────────────────┼───────────────────────────────────┤
│ CalDAV sync ETag / href     │ (nothing - dropped)           │ Not conv. │ Server-only; no PST slot           │ —                                 │
└─────────────────────────────┴───────────────────────────────┴───────────┴────────────────────────────────────┴───────────────────────────────────┘
```

---

## 👥 Contacts

_Thunderbird address book → PST contacts_

**Status:** Shipped. Distribution lists / groups are a deferred follow-up.

```
┌─────────────────────────────┬────────────────────────┬───────────┬────────────────────┬─────────────────────────────────────┐
│ Source field                │ Goes to                │ Status    │ Notes / Why        │ MAPI property                       │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Display name                │ Full name              │ Converted │                    │ PidTagDisplayName                   │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ First / middle / last       │ Name parts             │ Converted │                    │ PidTagGivenName / Surname           │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Email addresses             │ Email 1 / 2 / 3        │ Converted │                    │ PidLidEmail1EmailAddress            │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Phone numbers               │ Phone fields           │ Converted │ Mapped by type     │ PidTagBusinessTelephoneNumber       │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Mailing address             │ Address fields         │ Converted │                    │ PidLidWorkAddress*                  │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Organization / title        │ Company + job title    │ Converted │                    │ PidTagCompanyName / Title           │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Photo                       │ Contact photo          │ Converted │                    │ PidLidHasPicture + attachment       │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Notes                       │ Notes body             │ Converted │                    │ PidTagBody                          │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Birthday / anniversary      │ Date fields            │ Converted │                    │ PidTagBirthday / WeddingAnniversary │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Website / IM                │ URL / IM fields        │ Converted │                    │ PidLidHtml / PidLidInstantMessaging │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────┼─────────────────────────────────────┤
│ Distribution lists / groups │ PST distribution lists │ Planned   │ Deferred follow-up │ PidLidDistributionListMembers       │
└─────────────────────────────┴────────────────────────┴───────────┴────────────────────┴─────────────────────────────────────┘
```

---

## ☑️ Tasks

_Thunderbird to-dos → PST tasks_

**Status:** Full fidelity, including recurring tasks and attachments. Item relations are preserved in the body (no native Outlook slot).

```
┌─────────────────────────────┬────────────────────────┬───────────┬────────────────────────────────────┬─────────────────────────────┐
│ Source field                │ Goes to                │ Status    │ Notes / Why                        │ MAPI property               │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Title                       │ Task subject           │ Converted │                                    │ PidTagSubject               │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Notes / description         │ Body                   │ Converted │                                    │ PidTagBody                  │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Due date                    │ Due date               │ Converted │                                    │ PidLidTaskDueDate           │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Start date                  │ Start date             │ Converted │                                    │ PidLidTaskStartDate         │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Completed flag              │ Status = complete      │ Converted │                                    │ PidLidTaskComplete / Status │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Percent complete            │ % complete             │ Converted │                                    │ PidLidPercentComplete       │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Priority                    │ Importance             │ Converted │                                    │ PidTagImportance            │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Categories                  │ Categories             │ Converted │                                    │ PidNameKeywords             │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Reminders                   │ Reminder               │ Converted │                                    │ PidLidReminderSet           │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Recurring tasks             │ Recurring task series  │ Converted │ Master pattern; exceptions degrade │ PidLidTaskRecurrence        │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Task attachments            │ PST attachments        │ Converted │ Inline embedded; links in body     │ (attachment table)          │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Item relations (RELATED-TO) │ Preserved note in body │ Partial   │ No native Outlook relation slot    │ PidTagBody                  │
├─────────────────────────────┼────────────────────────┼───────────┼────────────────────────────────────┼─────────────────────────────┤
│ Assignees / task attendees  │ Task assignment        │ Planned   │ Deferred follow-up                 │ —                           │
└─────────────────────────────┴────────────────────────┴───────────┴────────────────────────────────────┴─────────────────────────────┘
```

---

## 🎨 Category colours

_Mail tags + calendar/task categories → baked-in Outlook master category list_

**Status:** Converted — colours are baked into the PST; rendering has one Outlook-side caveat (below).

Category *names* convert as shown in the tables above (mail tags, calendar and task categories → the item's
`Keywords`/categories). Their *colours* are baked into every converted PST as the Outlook **master category
list** — an `IPM.Configuration.CategoryList` hidden configuration item in a top-level "Calendar" folder — so
the file carries its own name→colour mapping with no Outlook automation, no COM, and no separate step. Each
colour is the one Thunderbird shows: your profile's colour override if set, otherwise Thunderbird's own
computed default. Every output PST carries the full union of categories across the conversion.

**Rendering caveat:** classic Outlook reads the master category list from your **primary/default** store only.
Open the converted PST as your primary store and categories render in colour; attach it as a *secondary* data
file and categorized items show their names but not their colours. See
**[how baked-in category colours work](HOW-CATEGORY-COLOURS-WORK.md)** for the mechanism and
**[Viewing category colours](VIEWING-CATEGORY-COLOURS.md)** for the steps. Classic Outlook on Windows only.
