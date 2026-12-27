# Compare Gmail Takeout translations automatically

Run from the repository root with Python 3.10 or newer.

    python -X utf8 tools/takeout-labels/audit.py --latest

This reads public source files from [Bichon](https://github.com/rustmailer/bichon/blob/main/crates/cli/src/mbox/gmail.rs)
and [Herold](https://github.com/hanshuebner/herold/blob/main/internal/import/gmail/labels.go).
Omit `--latest` to reproduce the comparison at pinned revisions.
No mailbox, Google login or manual export is required. This developer tool
does not run during conversions or change the converter's dictionary.

The JSON lists candidates missing from the local table. A conflict means
the sources disagree or a proposed unread name differs from ours.
Generic language entries also suggest candidates for regional variants.
Agreement alone cannot identify a system label. Look for a published header
such as [the French archived and sent example](https://github.com/rustmailer/bichon/issues/358)
and test both the label and a custom label in another language.

## Optional controlled experiment for contributors

[Google's export guide](https://support.google.com/accounts/answer/3024190?hl=en)
identifies the X-Gmail-Labels field. The language of the guide does not establish
the strings in a particular export. A [French importer](https://github.com/ldidry/gmail-mbox-to-imap#language)
also describes Non lus, but reports some unexpected unread results.

Use a test account. Have another account send four short plain messages with
these exact subjects in separate threads. Give all four one common label
CM-Probe and no other custom labels. Keep category and importance identical.
Open A and C. Leave B and D unopened, using the inbox checkboxes to change
their stars and archive D. Check the final state before exporting.

| Subject | Location | State | Star |
| --- | --- | --- | --- |
| CM-Test-A | Inbox | Read | Yes |
| CM-Test-B | Inbox | Unread | No |
| CM-Test-C | Archived | Read | No |
| CM-Test-D | Archived | Unread | Yes |

In [Takeout](https://takeout.google.com/), select only Mail and only CM-Probe.
Extract the small mbox outside the repository. Run from the repo root with Python 3.

    python -X utf8 tools/takeout-labels/probe.py "path/to/CM-Probe.mbox"

The script runs locally. It accepts up to 4 MiB and compares the label sets
of the four messages. A candidate must occur on exactly the expected pair.
A null result means absent or ambiguous. Some states may have no explicit
label. Never infer an archived label solely from a missing inbox label.

Review candidates locally before sharing. A custom label or automatic filter
matching the same pair could appear in the output. Repeat with fresh messages
and check the results. Record the Gmail and Google Account languages, export
date, and reviewed spellings only. Never commit mail or raw headers.
Check that the actual output language changed between runs. Add a regression
test with the observed strings and a custom label before updating GmailLabels.cs.
This experiment does not test drafts or establish that a spelling is universal.
