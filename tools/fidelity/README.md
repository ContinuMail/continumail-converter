# Fidelity corpus

Judges the converter from outside. Every case is an original message plus a hand-written description of
what must exist after conversion. The comparison uses only Python's standard library and an independent
PST reader (`tools/pst-validate`), never the converter's own code.

    python tools/fidelity/run.py --cli <converter> --validator <pst-validate> [--case NAME] [--mode development|release]
    python -m unittest discover tools/fidelity

`--cli` and `--validator` accept an `.exe`, a `.dll` or a file without extension. A missing tool is always
an error, and with `MAIL2PST_FIDELITY_REQUIRED=1`, as in CI, `--case` is refused. Exit code 0 means nothing unexpected, 1 differences, 2 the run could not start. Results go to
`tools/fidelity/out` (or `--output`): `metrics.json` with sizes, memory and disk use, and `results.json`
with the expected and actual value of every check that did not pass.

## What runs

| Path | Source | Checked |
| --- | --- | --- |
| Synthetic mbox → PST → mbox | all of `cases/` in one mbox | PST dump and exported mbox |
| Thunderbird mbox → PST | `native/<name>/input.mbox` | PST dump |
| Outlook PST → mbox | `native/<name>/input.pst` | exported mbox |
| Outlook PST → mbox → PST | the same file | PST dump of the second PST |

`native/` holds files made by Outlook or Thunderbird themselves, with synthetic content. Never make them
with our converter. Until it has any, development runs say so and release runs fail. Each folder has one
input file and an `expected.json`:
`{"description": "...", "outcome": "complete", "messages": [{"match": {"messageId": "<...>", "subject": "..."}, ...}]}`.
Each message takes the same keys as a case.

## expected.json

| Key | Meaning |
| --- | --- |
| `class`, `pst` | Message class, and property key to exact value, `"absent"`, `{"size", "sha256"}` or `{"mask", "value"}` for single bits |
| `visible` | Texts that must be in the body Outlook shows, in this order. HTML wins over plain text. An image counts as `[cid:...]` |
| `recoverable` | Texts that must be somewhere in the PST message, whatever Outlook's form for them is. `{"text", "orFile"}` also accepts a stored file with that SHA-256, because the dump has no file contents |
| `native` | Facts only a mail client can show, such as a valid signature. Always pending |
| `recipients`, `attachments` | Complete lists in order. An attached mail has `message` instead of `sha256`. `mimeType` is optional |
| `mbox` | `headers`, `structure`, `parts` (text or SHA-256 of the decoded content), `protected` (SHA-256 of raw signed bytes, by part number) and `state` |
| `outcome` | What the run must report for this message: `complete`, `complete-with-limitations`, `source-damaged` or `incomplete` |
| `knownFailures` | `{check, expected, actual, finding, stage}`. Long values can be `{"valueSha256": "..."}`, made with `compare.value_hash`. If the converter wrote the current time, `actual` is `{"runTime": true}`, accepted only for a time within that run |

Text hashes and texts use LF and UTF-8. A part with `"damaged": true` is broken in the original; it is
judged by the bytes that can still be read.

Headers, parts and state that `expected.json` does not mention are still compared with the original.
Added headers and parts are differences too.

Write values from the original message. Never run the converter and copy its answer. If you do not know how
Outlook itself stores something, write `{"value": ..., "pendingNative": true}` and put what the source holds in
`recoverable`.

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
| `pending-native:` | Outlook's own form is not proven yet | listed | fails |

The PST reader's `notices` are printed and never fail. Any error it reports about the file, a hidden item or a
message fails. Single values it could not read, and that no check asked for, are listed in development and fail
a release.

`knownFailures` describes the defects at commit 22a88ab. A fix must remove its entries. `finding` is the number
in the findings list, or a provisional `NEW-` name. `baseline.json` has the sizes at the same commit.

A difference is only ignored by a named rule in `compare.RULES`, and each rule has a test.

Messages are matched by Message-ID, subject and text, never by a special header. A message that matches
no case, or a case without a message, fails without hiding the others.

## Signed and encrypted cases

`make_protected.py` made these once, with throwaway keys that it deleted. `keys/` has the public halves, so
the signatures can be checked again. A new run gives new signatures and therefore new hashes.

## Limits

- The dump does not show the rows of folder tables, so a wrong subject in Outlook's message list is not seen.
- RTF-only bodies are unverified.
- One folder is converted. Folder trees and Thunderbird profiles are not covered.
- Signatures are compared as bytes. Whether a mail client accepts them is tested in Outlook and Thunderbird.
