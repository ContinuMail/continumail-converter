# Fuzzer

It makes up Thunderbird profiles, converts them to PST and back, and checks every value it put in. It looks for silent loss first: something that is missing or changed in the PST and that no issue code names.

Everything is made up. Addresses end in example.com, example.org or example.net.

## How one case runs

1. `gen.py` makes a case from a seed. A case is JSON. The same seed and generator version give the same case.
2. `tbprofile.py` writes the profile: mbox and Maildir folders, `.msf` files, `prefs.js`, calendars and tasks, address books, saved searches. The expected values are stated here, from the case. Nothing is read back through the converter.
3. The converter makes a PST. `pst-validate --dump-raw` reads it. It shares no code with the converter.
4. `judge.py` compares. Then the PST is exported to a profile, and for some cases converted and exported once more.

Every case also runs `discover`, `scan`, and a conversion that is cancelled or killed on its way (`untouched.py`). No command may change, add or remove a file of the profile. None may leave a folder `m2p-*` in the temporary folder, except when it was killed. Only the content of a `-shm` file is not compared, because SQLite writes locks there. A mail that `scan` could not convert because of an exception of ours is a `crash`, also when the run went on.

| Family | What it varies |
| --- | --- |
| mail | folders, tags, stars, read state, deleted mail, junk |
| mime | nested parts, encodings, character sets, file names, attached mail |
| pim | events, series, tasks, alarms, people, contacts, lists |
| search | saved searches |
| odd | valid but unusual, or not quite valid: strange dates, zones, folder names |
| damage | bytes cut, changed or repeated in a valid profile |

## Run it

Python 3.12 or later, no packages. Publish the converter and build the reader first:

    dotnet publish src/Mail2Pst.Cli -c Release -o out/cli
    cargo build --release --locked --manifest-path tools/pst-validate/Cargo.toml

    python tools/fuzz/fuzz.py selftest --cli out/cli/Mail2Pst.Cli --validator tools/pst-validate/target/release/pst-validate --work out/selftest
    python tools/fuzz/fuzz.py run --cli ... --validator ... --state out/fuzz --minutes 20
    python tools/fuzz/fuzz.py replay --cli ... --validator ... out/fuzz/findings/<number>

| Exit code | `run` | `replay` |
| --- | --- | --- |
| 0 | nothing new | the finding is not seen |
| 1 | new findings | the finding is seen |
| 2 | incomplete: stopped, disk limit, a check that never ran, or a fault of the fuzzer | no verdict |

`python tools/fuzz/test_fuzz.py` tests the runner without a converter. `selftest` puts one fault at a time into a copy of a good result and wants each one found. Run it after every change here.

## Findings

A finding is made as small as possible and stored in `findings/<number>`: the case, the profile, the expected values, what the reader saw, the report, and capped logs. `finding.json` has the seed, the revision and the command.

The number is made from the kind of difference and what is unusual in the smallest case. The same fault normally gets the same number.

`known.json` lists faults that are already written down elsewhere. They are labelled and still shown. An entry never hides a finding, but only one sample of it is kept.

| Kind | Meaning |
| --- | --- |
| silent-loss | a value differs and the report does not name it for this item |
| named-elsewhere | a value differs, and the report says something else about the item |
| extra | something that is not in the source |
| crash, hang, memory | the run itself |
| report | exit code, outcome and issues do not agree |
| unreadable | the reader cannot read a value |
| round-trip | another profile or PST after the way back |
| false-alarm | an issue without a reason in the case |
| source-changed | a file of the profile was touched, or a copy of it stayed behind |
| harness | a fault of the fuzzer, never counted as a pass |

A finding can still be a wrong expectation. Look at it before you call it a fault of the converter.

## What it cannot show

- What Outlook or Thunderbird display. It reads stored values.
- Mistakes that the generator and the converter share, such as a misread standard.
- Items it never makes: OLE objects and PSTs that Outlook wrote. `more.py` changes values in our own PSTs, which is not the same.

## More families

`more.py` has the same commands, and makes what `fuzz.py` does not: meetings in mail, S/MIME and PGP mail, large mail, values that were changed inside the PST, more kinds of damage, several options at once, databases with a journal or in the hands of another program, and the same conversion twice. The table at its top says what must hold for each. `pstedit.py` changes the PST from the text of [MS-PST], without our code. It needs its own `--state` folder, and a bundle of it is replayed with `more.py replay`.

## Server

`server/` has one systemd service and one timer. A batch takes about 50 minutes, and the next starts 10 minutes after it ends. The service has its own user, no network and no sudo. It stops when its folder is above 1.5 GB or less than 5 GB is free.

The server needs the .NET 10 SDK, Cargo and Python 3.12. From your own computer:

    tools/fuzz/server/deploy.sh SSH-CONFIG HOST              # the current commit
    tools/fuzz/server/deploy.sh SSH-CONFIG HOST --status
    tools/fuzz/server/deploy.sh SSH-CONFIG HOST --fetch DIR
    tools/fuzz/server/deploy.sh SSH-CONFIG HOST --suites     # the .NET suites
    tools/fuzz/server/deploy.sh SSH-CONFIG HOST --rollback
    tools/fuzz/server/deploy.sh SSH-CONFIG HOST --log        # after a lost connection

Only the source of a commit is sent. The build must pass `selftest` before it becomes the current one, and the change is one step. The build before it stays for a rollback. After a new build the old findings are run again, and the summary says which are gone.

The server needs no connection from outside. Batches run by the timer, and results stay there until you fetch them. Builds, suites and rollbacks run there as a unit of their own. When the connection is lost they go on, and every command can be run again.
