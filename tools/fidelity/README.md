# Fidelity corpus

Judges the converter from outside. Every case is an original message plus a hand-written description of
what must exist after conversion. The comparison uses only Python's standard library and an independent
PST reader (`tools/pst-validate`), never the converter's own code.

    python tools/fidelity/run.py --cli <converter> --validator <pst-validate> [--case NAME] [--mode development|release]
    python -m unittest discover tools/fidelity

`test_mutations.py` damages the result of a real run, one change at a time, and every change must fail. It needs
the two tools in `MAIL2PST_CLI` and `MAIL2PST_VALIDATOR`, and is skipped without them, except in CI.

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
- `{"description", "outcome", "deleted": true, "match"}`: its owner deleted it, so it must not come back.
- `{"case": "...", "outcome": "...", "outlookChange": [...]}`: Outlook read that case. The original and its expectation
  still count, except for the checks in `outlookChange`: `{check, value, reason}`. `value` is what Outlook itself stored,
  read from its PST, never what our converter gives. An entry that changes nothing is an error. What Outlook kept
  somewhere in its PST and we lose is a known failure, not a change by Outlook.

## expected.json

| Key | Meaning |
| --- | --- |
| `class`, `pst` | Message class, and property key to exact value or `"absent"`. Special values: `{"mask", "value"}` for single bits, `{"anyOf"}` for a choice, `{"texts"}` for several text parts in 0x1000, `{"people"}` for the entries in 0x004F, `{"headersSha256"}` for 0x007D |
| `visible` | The complete body that Outlook shows, one entry for each text part. HTML wins over plain text and has one line per block. An image counts as `[cid:...]` |
| `recoverable` | Texts that must be somewhere in the PST message, whatever Outlook's form for them is. `{"text", "orFile"}` also accepts a stored file with that SHA-256, because the dump has no file contents, and `{"text", "orProperty": {key: value}}` a property with that value |
| `native` | Facts only a mail client can show, such as a valid signature. Always pending |
| `recipients` | Complete list in order |
| `attachments` | Complete list in order. `flags` is 0x3714 and `hidden` 0x7FFE. An attached mail has `message` instead of `sha256`. `inReport` marks a part that a REPORT class may hold as properties |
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

`knownFailures` describes the defects at commit 22a88ab. A fix must remove its entries. `finding` is the number
in the findings list, or a provisional `NEW-` name. `baseline.json` has the
measurements at the same commit. It is for information only: nothing compares with it.

A difference is only ignored by a named rule in `compare.RULES`, and each rule has a test.

Messages are matched by Message-ID, subject and text, never by a special header. A message that matches
no case, or a case without a message, fails without hiding the others.

## Signed and encrypted cases

`make_protected.py` made these once, with throwaway keys that it deleted. `keys/` has the public halves, so
the signatures can be checked again. A new run gives new signatures and therefore new hashes.

## Limits

- The dump does not show the rows of folder tables, so a wrong subject in Outlook's message list is not seen.
- RTF-only bodies are unverified.
- Our export invents new boundaries in every run. After the export is judged, and before it is converted again, they are
  replaced with numbers of the same length, so that every hash can be recorded.
- 0x7C08 of the category list has a new GUID and time in every run, so only its size is compared.
- One folder is converted. Folder trees and Thunderbird profiles are not covered.
- Signatures are compared as bytes. Whether a mail client accepts them is tested in Outlook and Thunderbird.
