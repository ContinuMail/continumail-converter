# ContinuMail fidelity standard

This standard applies to every format, direction, client, release and change that can affect user data, including performance work, dependency updates, recovery and reporting. It defines acceptance criteria: what the project works towards and tests against. It is not a promise that every conversion meets each of them. [Conversion fidelity](CONVERSION-FIDELITY.md) describes what the product does today, with its known limits and exceptions.

## What 1:1 means

Start with the same item in a native destination client. A user opening the migrated item should find the same information, in the same context, and be able to do the same things. Compare against the data actually available at the source. Never invent a missing value or claim to recover bytes the source no longer contains.

| Dimension | Evidence required |
| --- | --- |
| Completeness | Reconcile every selected folder, item, meaningful field, part and relationship, including hidden data that affects behaviour. Account for empty values, order, multiplicity and intentional duplicates. Detect additions as well as omissions. |
| Authenticity | Compare binary files, encrypted payloads and protected representations byte for byte. Preserve signature coverage and verification results under equivalent conditions. Preserve available original text, markup, headers and metadata. |
| Presentation | Compare with an independently created native control in the same client. Check placement, formatting, inline resources, attachment visibility, names and accessibility. Isolate client rendering differences. |
| Function | Exercise the item after reopening, indexing and ordinary edits. Verify actions, identity, relationships, dates, recurrence, reminders and state. Repeat without ContinuMail installed. |
| Safety | Keep sources unchanged. Protect existing destination data, privacy and recovery. Test interruption, retry and rollback. |
| Efficiency | Measure output, private preservation bytes, peak temporary disk and memory separately. Explain growth against a native control. |

Three kinds of fidelity are proven separately. None may stand in for another, and a round trip that uses kept original bytes must never hide a wrong item in the destination.

| Kind | Requirement |
| --- | --- |
| Native | The item opens, displays and behaves correctly in the destination program. |
| Information | All available information, relationships, identities, metadata and payloads are kept. |
| Byte | The original of every unchanged source message can be given back exactly. |

Exact bytes and a valid signature are separate claims. Never call a signature valid because the bytes were kept.

## Mapping rules

1. Investigate how the destination creates and stores the equivalent item. Prefer native objects and properties. Internal records required by the destination are legitimate when they reproduce source behaviour.
2. Preserve structure and intent. Never manufacture visible attachments, substitute messages, explanatory body text, placeholder values or unrelated records to make a mapping easier. An additional workflow that the user can turn off must be disclosed, counted separately and reversible. One is on by default: values of a contact that Thunderbird has no field for are shown as lines at the end of its note.
3. Store each payload once wherever possible. Retain only necessary, tested supplementary information. Never duplicate large binaries or merge distinct source items for space savings.
   Exception, because a mail can only be proven unchanged by its bytes: keep what is needed to give back every unchanged source message byte for byte, when tests prove it. Store each file once and refer to it by its own place, with a check of its content; a file name is not enough. Keep the encoded form only where it cannot be made again exactly. Rule 4 applies to all of it, and a user must be able to make a copy without it.
4. Treat supplementary information as sensitive. Test persistence, copying, forwarding, deletion and export. Prevent disclosure of hidden recipients or prior content. Never restore stale values over edits. If safe reconciliation cannot be established, report the uncertainty.
5. A structural difference is acceptable only when a scoped test proves it irrelevant to every affected dimension, including signatures. Record the exact condition and comparison rule. No global permission to rewrite headers, encodings, line endings, bodies or containers.
6. When a native equivalent appears unavailable, document the attempted mappings, native control, affected versions, user impact and recovery evidence. A warning cannot justify avoidable degradation. An unresolved conflict between storage and authenticity blocks acceptance.

## Outcome rules

| Result | Required action |
| --- | --- |
| Verified equivalent | All applicable checks pass. Count as complete. |
| Preserved with a compatibility limitation | All information is demonstrably recoverable, but a destination capability differs. Explain the effect and recovery path. Show a distinct result. |
| Incomplete or unverified | Any missing, invented, corrupted, inaccessible or unaccounted data, failed verification or unknown coverage. Retain recoverable work safely, withhold normal completion and return failure to automation. |

The worst outcome governs the run. Report source defects separately from introduced defects. A previously invalid signature must remain distinguishable from a newly broken one and from missing verification credentials. User exclusions must be explicit and counted. Never count unreadable content as excluded. Keep diagnostics local and content-free by default.

## Required evidence for future changes

For each affected mapping, include this record in the design or review. Explain any inapplicable checks.

- Identify the source feature, direction, destination version and native reference.
- Describe expected content, visibility, actions, relationships and exact bytes. Identify any supplemental storage, lifetime and size.
- Supply an independent input, expected result, destination readback and relevant native-client checks. Test both directions and round trips where supported. A converter reading its own output alone cannot establish fidelity.
- Include failure cases, edit behaviour, privacy checks and resource measurements. For a defect, demonstrate a failing regression case before the fix.
- Update CONVERSION-FIDELITY.md, the texts of the app and the command line output as applicable. Keep claims within demonstrated coverage.

Reviewers block unexplained differences, known reproducible conversion loss, false success, unsafe writes and avoidable duplication. Only proven destination limitations qualify for owner acceptance. Record approval, scope, evidence and a retest trigger. Reopen affected checks when a format, dependency, client or mapping changes.
