# Fidelity corpus

Judges the converter from outside. Every case is an original message plus a hand-written description of
what must exist after conversion. The comparison uses only Python's standard library and an independent
PST reader (`tools/pst-validate`), never the converter's own code.

    python tools/fidelity/run.py --cli <converter> --validator <pst-validate> [--case NAME] [--mode development|release]
    python -m unittest discover tools/fidelity

`test_mutations.py` damages the result of a real run, one change at a time, and every change must fail. It needs
the two tools in `MAIL2PST_CLI` and `MAIL2PST_VALIDATOR` (or `MAIL2PST_PST_VALIDATOR`), and is skipped without them, except in CI.

`--cli` and `--validator` accept an `.exe`, a `.dll` or a file without extension. A missing tool is always
an error, and with `MAIL2PST_FIDELITY_REQUIRED=1`, as in CI, `--case` is refused. Exit code 0 means nothing unexpected, 1 differences, 2 the run could not start. Results go to
`tools/fidelity/out` (or `--output`): `metrics.json` with sizes, memory and disk use, and `results.json`
with the expected and actual value of every check that did not pass.

## What runs

| Path | Source | Checked |
| --- | --- | --- |
| Synthetic mbox → PST → mbox | all of `cases/` in one mbox | PST dump and exported mbox |
| Thunderbird mbox, with its index `input.msf` → PST → mbox | `<name>/input.mbox` | PST dump and exported mbox |
| Outlook PST → mbox | `<name>/input.pst` | exported mbox |
| Outlook PST → mbox → PST | the same file | PST dump of the second PST |

`fixtures/fidelity-native/` holds files made by Outlook or Thunderbird themselves, with synthetic content. Never make
them with our converter. Each folder has one input file and an `expected.json`:
`{"description": "...", "folder": "...", "hiddenItems": {"<folder>/<class>": {"0x7C08": <bytes>}}, "messages": [...]}`, with
the messages in source order. The three folders in `run.REQUIRED_NATIVE` must be there in CI and for a release.
A message is stated in one of three ways:

- In full, with the same facts as a case and `"match": {"messageId": "<...>", "subject": "..."}`.
- `{"description", "outcome", "deleted": true, "match"}`: its owner deleted it, so it must not come back when the user
  asks to leave deleted mail out. The runner asks for that whenever the mail has an index.
- `{"case": "...", "outcome": "...", "outlookChange": [...]}`: Outlook read that case. The original and its expectation
  still count, except for the checks in `outlookChange`: `{check, value, reason}`. `value` is what Outlook itself stored,
  read from its PST, never what our converter gives. An entry that changes nothing is an error. What Outlook kept
  somewhere in its PST and we lose is a known failure, not a change by Outlook.
  `decidedChange` has the same form and is for the one case where the same form as the original would be worse for
  the reader. Each entry needs a decision by the owner of the project, evidence from the mail programs, and a test
  that no text can be lost behind it. Today that is `broken-boundary` alone: with its own header field Thunderbird
  shows an empty mail, so the export says plain text.

## expected.json

| Key | Meaning |
| --- | --- |
| `class`, `pst` | Message class, and property key to exact value or `"absent"`. Special values: `{"mask", "value"}` for single bits, `{"anyOf"}` for a choice, `{"texts"}` for several text parts in 0x1000, `{"people"}` for the entries in 0x004F, `{"headersSha256"}` for 0x007D. For a mail that Outlook read, that check has one ID for each field, `pst.0x007D[subject]`, and `[order]`. Together they are as strict as the hash |
| `visible` | The complete body that Outlook shows, one entry for each text part. HTML wins over plain text and has one line per block. An image counts as `[cid:...]` |
| `recoverable` | Texts that must be somewhere in the PST message, whatever Outlook's form for them is. `{"text", "orFile"}` also accepts a stored file with that SHA-256, because the dump has no file contents, and `{"text", "orProperty": {key: value}}` a property with that value |
| `native` | Facts only a mail client can show, such as a valid signature. Always pending |
| `recipients` | Complete list in order |
| `attachments` | Complete list in order. `flags` is 0x3714 and `hidden` 0x7FFE. An attached mail has `message` instead of `sha256`. `inReport` marks a part that a REPORT class may hold as properties. `nameMadeUp` says that the source has no name: the attachment must then hold our mark with exactly the stored name. Without it a mark is a failure |
| `mbox` | `headers`, `structure`, `parts` (text or SHA-256 of the decoded content), `protected` (SHA-256 of raw signed bytes, by part number) and `state` |
| `outcome` | What the run must report for this message: `complete`, `complete-with-limitations`, `source-damaged` or `incomplete` |
| `pendingActual` | For every pending check the value the converter gives today |
| `knownFailures` | `{check, expected, actual, finding, stage}`. Long values can be `{"valueSha256": "..."}`, made with `compare.value_hash`. If the converter wrote the current time, `actual` is `{"runTime": true}`, accepted only for a time within that run. |

`compare.CORE_PROPERTIES` and `compare.CORE_ATTACHMENT` must be stated for every message and attachment, also when
the answer is `"absent"`. A property in the dump that is neither stated, derived from other facts nor listed in
`compare.UNCHECKED_PROPERTIES` with a reason is a failure. So is a derived one that is missing, unless
`compare.MAY_BE_ABSENT` gives the reason.

A part with a file name or marked as attachment is a file: its decoded bytes are compared, also when it is text.
For text parts, hashes and texts use LF and UTF-8. A part with `"damaged": true` is broken in the original; it is
judged by the bytes that can still be read.

Headers, parts and state that `expected.json` does not mention are still compared with the original.
Added headers and parts are differences too.

Write values from the original message. Never run the converter and copy its answer. If you do not know how
Outlook itself stores something, write `{"value": ..., "pendingNative": true}`, put today's value in
`pendingActual` and what the source holds in `recoverable`.

## Verdicts

| Printed | Meaning | Development | Release |
| --- | --- | --- | --- |
| `check` | A difference nobody has recorded | fails | fails |
| `changed:` | A known failure with another wrong value | fails | fails |
| `fixed:` | A known failure that passes now; remove its entry | fails | fails |
| `not-run:` | A known failure whose check did not run | fails | fails |
| `unverified:` | A reader could not read the value | fails | fails |
| `corpus:` | `expected.json` contradicts `input.eml` | fails | fails |
| `known:` | A known failure with exactly the recorded value | listed | fails |
| `pending-native:` | Outlook's own form is not proven yet. Printed with both values when they differ | listed | fails |
| `changed-pending:` | A pending check no longer has the value in `pendingActual` | fails | fails |
| `unrecorded-pending:` | A pending check without a value in `pendingActual` | fails | fails |

The PST reader's `notices` are printed and never fail. Any error it reports, about the file, a hidden item, a
message or a single value, fails in both modes, whether or not a check asked for that value.

The whole run also fails when a message is in another folder than `Fidelity`, when the PST or the export is not in
source order, when the hidden items are not exactly `run.HIDDEN_ITEMS`, or when the export does not end with exit
code 0 and a complete outcome.

`knownFailures` describes the known defects. A fix must remove its entries. `finding` is a short
name for the defect. `baseline.json` has measurements from the time before 0.4.0. It is for information only: nothing
compares with it.

A difference is only ignored by a named rule in `compare.RULES`, and each rule has a test.

Messages are matched by Message-ID, subject and text, never by a special header. A message that matches
no case, or a case without a message, fails without hiding the others.

## Signed and encrypted cases

`make_protected.py` made these once, with throwaway keys that it deleted. `keys/` has the public halves, so
the signatures can be checked again. A new run gives new signatures and therefore new hashes.

## Calendars, contacts, tasks and saved searches

`pim.py --cli ... --validator ...` writes four Thunderbird profiles from `pim_cases.py`, converts them, and compares
every property of every item with a value worked out from the source and Microsoft's documents. It takes some seconds.

- A property that no expectation names fails the run. `NOT_COMPARED` in `pim.py` lists the few that are not compared, and why.
- An expected value never comes from the output of the converter. If the documents leave a choice, the comparison says so.
- `pim_known.json` has the faults that are known, word by word. A known one with another value is new, and one that is gone
  fails until its entry is removed. Never add an entry to get a green run: first find out who is right.
- Saved searches are compared there on their way back too. For contacts see `contacts_back.py`. For calendars and tasks see `calendar_out.py`.
- `textsearch.py` has the converter's rule for searches with text a second time. `pim.py` runs it on random mail and searches (one fixed
  seed; `python tools/fidelity/textsearch.py <cli> <validator> 1 40` runs more). An Outlook search must be there exactly when the rule
  says so, and must find in the PST what the criteria find in the source. `text_hits.json` has what Outlook 16, Thunderbird 162 and 153.9
  found among the same synthetic mails; `test_textsearch.py` and `TextSearchTests.cs` check both rules against it. How the programs
  find text in random mail is a model, not a measurement.
- The rules of repeated items, time zones and the profile come from `tools/fuzz`, so both tools have one truth. They need
  the Python package `tzdata` on Windows.
- `test_pim.py` changes every stored value of a real run, one at a time, and each change must be found.
- Not covered: how Outlook shows an item, repeat rules beyond those of the cases, PST files with several parts, and calendars of a
  server. `tools/fuzz` makes random items, but compares fewer values of each.

## Calendars and tasks for Thunderbird

`calendar_out.py --cli ... --validator ... --exporter ...` converts the same profiles, exports their calendars and tasks with
`tools/calendar-export`, and reads the iCalendar files with its own code: lines, rules, time zones and dates.

- The items as they are must have every line that Thunderbird had. The same items without the note of the import (a clean copy) are
  compared as items of Outlook: every date on the clock and in UTC until 2034, people, files, reminders, and an account of every value.
- `--random 500 --seed 3` takes made-up items of `tools/fuzz` instead.
- Not covered: layouts that only Outlook writes, such as old series without a zone or text in RTF. Those are in `OutlookItemsTests.cs`.
  How Thunderbird itself shows a file is not tested here.

## The recipient in folders for outgoing mail

`outgoing.py --cli ... --validator ...` writes a profile with three accounts, in which each folder says whether Thunderbird shows the
recipient there and why. It converts it with `--profile` and with `--config`, and compares every value of the views with Outlook's own
(two hashes stand for its bytes). It also proves that the rest of the PST and the export are the
same without the views, and that `clean-copy` and `accept` keep them. `test_outgoing.py` changes every value, and each change must be found.
Not covered: PST files with several parts (`OutgoingViewsRoundTripTests.cs`), and how Outlook shows the folders.

## Limits

- The dump does not show the rows of folder tables, so a wrong subject in Outlook's message list is not seen.
- RTF-only bodies are unverified.
- Our export invents new boundaries in every run. After the export is judged, and before it is converted again, they are
  replaced with numbers of the same length, so that every hash can be recorded.
- 0x7C08 of the category list has a new GUID and time in every run, so only its size is compared.
- `run.py` converts one folder of mail. Folder trees are not covered. `pim.py` converts whole profiles, but only for what is not mail.
- Signatures are compared as bytes. Whether a mail client accepts them is tested in Outlook and Thunderbird.
