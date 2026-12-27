<!-- SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail) -->
<!-- SPDX-License-Identifier: GPL-3.0-or-later -->
# Fuzz targets for libFuzzer (test tool, not shipped)

[SharpFuzz](https://github.com/Metalnem/sharpfuzz) tells libFuzzer which code an input reaches, so it finds its own way
into a parser. `tools/fuzz` is the other fuzzer: it makes whole profiles and knows what must come out. This project is not
in `Mail2Pst.sln`. Its assembly is called `Mail2Pst.Core.Tests`, because that name may see the internal types.

## Targets

An input fails with an exception that the code does not document, with one of the properties below, after 12 seconds, or
with too much memory. Each property is explained where it is checked.

| Target | Properties |
| --- | --- |
| `mork`, `mbox` | No exception that the parser does not document. One that the parser catches for a single mail counts too (also in `mail`, `text`, `roundtrip`) |
| `msf` | A folder name and a saved search that the export writes are read as they were. A damaged index keeps the sound rows |
| `settings` | A damaged line of `prefs.js` costs only itself. A written value is read as it was, and both readers agree. Tag keys and the category list come back |
| `search` | `virtualFolders.dat` is read as written. The criteria for Outlook come back as the same ones |
| `vcard` | Folds and escapes change nothing. A value is in the contact or in a warning |
| `charset` | Each character set of `WebEncodings` gives the same text in one piece and in random small ones, after a reset, and with too little room. Damage stays on its line |
| `ical`, `series` | Folds, people, parameters and alarms. The dates of a series are those that a slow count finds |
| `meeting` | A meeting says what its text says, and a line that Outlook has no place for prevents it. Kept values come back, and changed ones do not count |
| `mail` | A damaged mail leaves the ones around it whole. A scan counts the same mails. The kept original is exact |
| `text`, `rtf` | The export of built texts, names and files reads back the same, with no false alarm |
| `contacts-db`, `calendar-db` | A cell of the wrong kind costs one item. Every item is converted or said to be lost |
| `pst` | One damaged block of a PST costs only what is in it, and the report says so. The checksums are right again after the damage |
| `clean` | The clean copy of a damaged PST: the source is only read, an error leaves nothing behind, and a finished copy has every value of every mail and right checksums. Also ties lists of subnodes, attached mails, folders and index pages into loops, and damages the header and the maps |
| `roundtrip` | Mail to PST and back: one mail stays one, the original is exact, and without it all that is shown is the same |

`planted` fails for every index with a row in a table. It proves a build.

A check that compares two halves of our own code cannot see a fault that both have. `tools/fuzz` can.

## Without the fuzzer

`FuzzReplayTests` in the Integration suite runs the first inputs and every case of `Cases.cs`. It also fails when no first
input reaches a property. By hand, after `dotnet build tools/Mail2Pst.Fuzz -c Release`:

```bash
fuzz=tools/Mail2Pst.Fuzz/bin/Release/net10.0/Mail2Pst.Core.Tests
$fuzz targets
$fuzz mbox-replay fixtures          # exit 0: every input was tested and showed nothing. 2: one could not be tested
$fuzz signature mbox input.bin      # the name of a finding, exit 1
$fuzz shrink mbox input.bin small.bin
$fuzz mutate vcard 1 60             # a simple search without coverage: seed 1, 60 seconds
```

A new finding becomes a line in `Cases.cs` with its name. When the fault is repaired, the name becomes `null`.

A stack overflow ends the process. On Windows it also puts a box on the screen, and no error mode prevents that when the service for error
reports is off. So there every mode that runs an input starts itself again under a guard (`Guard.cs`), which ends the process first and reports
it. `guard SECONDS <mode> ...` adds a time limit. `plant overflow` and `plant hang` prove it: they end with `ENDED`, and the System log gets no
new event 26. `mutate` writes each input to the file in `MAIL2PST_FUZZ_LAST` before it runs it. `clean-file` and `pst-file` write the PST that
an input stands for.

## With libFuzzer

On ARM64 or x64 Linux. `server/install.sh` has the exact steps with versions and checksums. In short:

1. `dotnet publish` this project twice, as `plain` and `instrumented`. Run `sharpfuzz` on `Mail2Pst.Core.dll` of the second.
2. Compile `libfuzzer-dotnet.cc` with `clang++ -fsanitize=fuzzer '-D__builtin_trap()=abort()'`. **Without that change no
   finding is saved on ARM64:** the driver stops with a trap that libFuzzer does not catch there.
3. `python3 server/runner.py prove ...` must see many more paths with the counters than without them, and must find `planted` in an input that has it. Only then does a quiet run say anything.

- No code of the product may run before `Fuzzer.LibFuzzer.Run`. The counters have no memory yet, and the process ends.
- `-rss_limit_mb` sees only the driver. The limit for .NET is `DOTNET_GCHeapHardLimit` and a check in `Harness.cs`.

## Server

`server/deploy.sh SSH-CONFIG HOST` builds and proves the last commit there and starts the timer. A batch is 20 minutes of
`tools/fuzz/more.py` and 35 minutes of these targets, then 5 minutes of rest. It has its own user, no network, and limits on
CPU, memory and disk. Findings stay in `/var/lib/continumail-harness/state`, one folder for each name, and a new build looks
at all of them again.

`--status` shows the summary, `--fetch DIR` copies the findings, `--stop` ends it.

## Private data

Nothing real goes into a corpus, a case or the server. If you try your own files on your own computer, keep them in
`testdata/fuzz/`, which Git ignores, and write a synthetic case for what you find.
