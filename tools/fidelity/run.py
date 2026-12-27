# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Converts the fidelity corpus once and judges every message with compare.py. See README.md.

Exit code: 0 nothing unexpected, 1 differences, 2 the run could not start.
"""

import argparse
import ctypes
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from collections import Counter, namedtuple
from pathlib import Path

import compare
import originals
import signatures

HERE = Path(__file__).resolve().parent
NATIVE = HERE.parent.parent / "fixtures" / "fidelity-native"
REQUIRED_NATIVE = ("outlook-eml", "thunderbird-index-appended", "thunderbird-index-rewritten")
TIMEOUT_SECONDS = 600
OUTCOMES = ["complete", "complete-with-limitations", "source-damaged", "incomplete"]  # Worst last.
EXIT_CODES = {"complete": 0, "complete-with-limitations": 0, "source-damaged": 3, "incomplete": 4}
FOLDER = "Fidelity"
MAIL_ROOT = "Mail/ContinuMail/"
NO_COLOUR = "#7D7d7F"
PREFS = "prefs.js"
TAG_TABLE = ".continumail-tags.json"
# A category list would be hidden, but no case has a tag with a colour.
HIDDEN_ITEMS = {}
ORIGINS = {"notice": 0, "destination": 1, "source": 2, "converter": 3}

Case = namedtuple("Case", "name original expected key changes", defaults=[()])
Key = namedtuple("Key", "message_id subject text same")
Run = namedtuple("Run", "exit events report stdout peak_memory peak_disk")


class SetupError(Exception):
    pass


# --- Corpus ---------------------------------------------------------------------------------------

def _clean(text):
    return " ".join(text.split()) if isinstance(text, str) and text.strip() else None


def _first_visible(expected):
    visible = expected.get("visible", [])
    return next(iter(visible["value"] if isinstance(visible, dict) else visible), "")


def _check_expectation(name, expected):
    try:
        compare.validate(expected)
        compare.require_complete(expected)
    except ValueError as error:
        raise SetupError(f"{name}: {error}")
    if expected["outcome"] not in OUTCOMES:
        raise SetupError(f"{name}: outcome must be one of {', '.join(OUTCOMES)}")


def load_cases(folder, only):
    cases = []
    for path in sorted(p for p in folder.iterdir() if p.is_dir()):
        if only and path.name != only:
            continue
        original = (path / "input.eml").read_bytes()
        expected = json.loads((path / "expected.json").read_text("utf-8"))
        _check_expectation(path.name, expected)
        entity = compare.Entity(original)
        key = Key(_clean(entity.header("message-id")), _clean(compare.decode_words(entity.header("subject") or "")),
                  _first_visible(expected), original)
        cases.append(Case(path.name, original, expected, key))
    if not cases:
        raise SetupError(f"no case {only or ''} in {folder}")
    return cases


def load_native(folder, cases):
    """Fixtures made by Outlook (input.pst) or Thunderbird (input.mbox): [(source file, expectation, cases)].

    A message is described in full, or names the synthetic case that Outlook read, plus outlookChange."""
    known, fixtures = {case.name: case for case in cases}, []
    for path in sorted(p for p in folder.iterdir() if p.is_dir()) if folder.is_dir() else []:
        sources = [path / name for name in ("input.pst", "input.mbox") if (path / name).is_file()]
        if len(sources) != 1 or not (path / "expected.json").is_file():
            raise SetupError(f"native/{path.name} needs expected.json and one input.pst or input.mbox")
        fixture = json.loads((path / "expected.json").read_text("utf-8"))
        missing = {"description", "folder", "hiddenItems", "messages"} - set(fixture)
        if missing or not fixture["messages"]:
            raise SetupError(f"native/{path.name} does not state {', '.join(sorted(missing)) or 'any message'}")
        members = []
        for i, expected in enumerate(fixture["messages"]):
            name = f"native/{path.name}[{i}]"
            if "case" in expected:
                members.append(_from_case(f"native/{path.name}/{expected['case']}", known.get(expected["case"]), expected))
                continue
            _check_expectation(name, expected)
            wanted = expected.get("match", {})
            key = Key(_clean(wanted.get("messageId")), _clean(wanted.get("subject")), _first_visible(expected), None)
            members.append(Case(name, None, expected, key))
        fixtures.append((sources[0], fixture, members))
    return fixtures


def _from_case(name, case, stated):
    """The case as Outlook stored it. Its known failures and pending values are its own."""
    if case is None:
        raise SetupError(f"{name}: no such case")
    if set(stated) - {"case", "outcome", "outlookChange", "decidedChange", "pendingActual", "knownFailures"} or "outcome" not in stated:
        raise SetupError(f"{name}: a message from a case states case and outcome, and may state outlookChange, decidedChange, "
                         "pendingActual and knownFailures")
    expected = {key: value for key, value in case.expected.items() if key not in ("native", "pendingActual")}
    expected.update(outcome=stated["outcome"], knownFailures=stated.get("knownFailures", []),
                    pendingActual=stated.get("pendingActual", {}))
    _check_expectation(name, expected)
    try:
        changes = stated.get("outlookChange", []) + stated.get("decidedChange", [])
        compare.validate_changes(changes)
    except (ValueError, KeyError) as error:
        raise SetupError(f"{name}: {error}")
    expected = compare.name_fields(expected, case.original)
    subject = next((c["value"] for c in stated.get("outlookChange", []) if c["check"] == "mbox.header[subject]"), None)
    key = case.key._replace(subject=_clean(subject[0])) if subject else case.key
    return Case(name, case.original, expected, key, tuple(changes))


def match(wanted, found):
    """{index in wanted: index in found}. Certain keys first; anything ambiguous stays unmatched."""
    pairs = {}

    def group(items, used, key):
        groups = {}
        for i, item in enumerate(items):
            value = key(item) if i not in used else None
            if value is not None:
                groups.setdefault(value, []).append(i)
        return groups

    def pair(key):
        candidates = group(found, set(pairs.values()), key)
        for value, mine in group(wanted, pairs, key).items():
            theirs = candidates.get(value, [])
            copies = len({wanted[i].same for i in mine}) == 1 and wanted[mine[0]].same is not None
            if len(mine) == len(theirs) == 1 or copies:
                pairs.update(zip(mine, theirs))

    def pair_by_text(key):
        """Within messages that share a key, the first visible string decides."""
        used = set(pairs.values())
        for i, item in enumerate(wanted):
            if i in pairs or not item.text:
                continue
            hits = [j for j, other in enumerate(found)
                    if j not in used and key(other) == key(item) and item.text in other.text]
            rivals = [k for k, other in enumerate(wanted)
                      if k != i and k not in pairs and key(other) == key(item) and other.text == item.text]
            if len(hits) == 1 and not rivals:
                pairs[i] = hits[0]
                used.add(hits[0])

    def both(item):
        return (item.message_id, item.subject) if item.message_id and item.subject else None

    pair(both)
    pair_by_text(lambda item: (item.message_id, item.subject))
    pair(lambda item: item.message_id)
    pair(lambda item: item.subject)
    pair_by_text(lambda item: None)
    pair(lambda item: None if item.message_id or item.subject else "nothing")
    return pairs


def mbox_key(message):
    entity = compare.Entity(message)
    texts = [leaf.content()[0] for leaf in entity.leaves() if leaf.is_text()]
    return Key(_clean(entity.header("message-id")), _clean(compare.decode_words(entity.header("subject") or "")),
               "\n".join(texts), None)


def pst_key(message):
    props = {k.upper(): v for k, v in message.get("props", {}).items()}
    subject = props.get("0X0037")
    subject = re.sub(r"\A\x01.", "", subject, flags=re.S) if isinstance(subject, str) else None
    return Key(_clean(props.get("0X1035")), _clean(subject), "\n".join(compare.searchable(message)), None)


# --- Tools ----------------------------------------------------------------------------------------

def tool(path):
    path = Path(path).resolve()
    if not path.is_file():
        raise SetupError(f"tool not found: {path}")
    return {".py": [sys.executable], ".dll": ["dotnet"]}.get(path.suffix.lower(), []) + [str(path)]


def _tree_size(folder):
    total = 0
    for base, _, files in os.walk(folder):
        for name in files:
            try:
                total += os.path.getsize(os.path.join(base, name))
            except OSError:
                pass  # Deleted while we were looking.
    return total


def _peak_memory(process):
    """Peak working set of a finished child on Windows, or None. Elsewhere see execute()."""
    class Counters(ctypes.Structure):
        _fields_ = [("cb", ctypes.c_uint32), ("faults", ctypes.c_uint32)] + [
            (name, ctypes.c_size_t) for name in ("peak", "now", "a", "b", "c", "d", "e", "f")]
    counters = Counters(cb=ctypes.sizeof(Counters))
    query = ctypes.windll.psapi.GetProcessMemoryInfo
    query.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32]
    return counters.peak if query(int(process._handle), ctypes.byref(counters), counters.cb) else None


def execute(command, work):
    """Runs one tool with its temporary files inside `work`, and measures it."""
    temp = work / "temp"
    temp.mkdir(exist_ok=True)
    environment = dict(os.environ, TEMP=str(temp), TMP=str(temp), TMPDIR=str(temp))
    before, peak_disk, finished = _tree_size(work), 0, threading.Event()

    def watch():
        nonlocal peak_disk
        while True:
            last = finished.is_set()
            peak_disk = max(peak_disk, _tree_size(work) - before)
            if last:
                return
            finished.wait(0.05)

    with open(work / "stdout", "w+b") as out, open(work / "stderr", "w+b") as err:
        process = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=out, stderr=err, env=environment)
        watcher = threading.Thread(target=watch)
        watcher.start()
        killer = threading.Timer(TIMEOUT_SECONDS, process.kill)
        killer.start()
        try:
            if os.name == "nt":
                code = process.wait()
                memory = _peak_memory(process)
            else:
                _, status, usage = os.wait4(process.pid, 0)
                code = process.returncode = os.waitstatus_to_exitcode(status)
                memory = usage.ru_maxrss * (1 if sys.platform == "darwin" else 1024)
        finally:
            killer.cancel()
            finished.set()
            watcher.join()
        out.seek(0)
        stdout = out.read().decode("utf-8", "replace")
    events = []
    for line in stdout.splitlines():
        try:
            event = json.loads(line)
        except ValueError:
            continue
        if isinstance(event, dict):
            events.append(event)
    report = {}
    path = next((e["report"] for e in reversed(events) if isinstance(e.get("report"), str)), None)
    if path and os.path.isfile(path):
        report = json.loads(Path(path).read_text("utf-8-sig"))
    return Run(code, events, report, stdout, memory, peak_disk)


def reader_errors(value, path=""):
    """(path, text) for every value the PST reader could not read."""
    if isinstance(value, dict):
        if value.get("error"):
            yield path, str(value["error"])
        for key, item in value.items():
            if key != "notices":
                yield from reader_errors(item, f"{path}.{key}" if path else key)
    elif isinstance(value, list):
        for i, item in enumerate(value):
            yield from reader_errors(item, f"{path}[{i}]")


def reader_notices(value):
    """Remarks of the PST reader about files it could read in full. Outlook's own files cause them too."""
    if isinstance(value, dict):
        own = value.get("notices", [])
        return own + [n for key, item in value.items() if key != "notices" for n in reader_notices(item)]
    return [n for item in value for n in reader_notices(item)] if isinstance(value, list) else []


class Pipeline:
    """Runs the tools in numbered folders under one temporary folder and keeps their measurements."""

    def __init__(self, cli, validator, work):
        self.cli, self.validator, self.work = cli, validator, work
        self.count, self.problems = 0, []

    def _folder(self):
        self.count += 1
        folder = self.work / str(self.count)
        folder.mkdir()
        return folder

    def convert(self, mbox, index=None, originals=False):
        """index: Thunderbird's .msf file for this mbox, as the app finds it in a profile.
        originals: keep the bytes of every mail. Without them the mail must be made again from what Outlook has, as it
        is after every edit, so most checks run that way."""
        folder = self._folder()
        source = {"path": str(mbox), "type": "maildir" if mbox.is_dir() else "mbox", **({"msfPath": str(index)} if index else {})}
        # Mail marked as deleted stays away only when the user asks for that, as the app offers for a profile.
        config = {"dropExpunged": index is not None, "keepOriginals": originals, "outputs": [{"name": "Fidelity", "sources": [source]}]}
        (folder / "config.json").write_text(json.dumps(config), "utf-8")
        run = execute([*self.cli, "convert", "--config", str(folder / "config.json"), "--output",
                       str(folder / "out")], folder)
        # An incomplete run may leave its PST in a "partial" folder, which is judged all the same.
        found = sorted((folder / "out").rglob("*.pst"))
        if len(found) != 1:
            self.problems.append(f"run.convert: exit {run.exit} with {len(found)} PST files. {self._message(run)}")
        return run, found[0] if len(found) == 1 else None

    def dump(self, pst):
        """The whole dump, or None when there is no usable one."""
        if pst is None:
            return None
        run = execute([*self.validator, "--dump", str(pst)], self._folder())
        try:
            data = json.loads(run.stdout)
            if run.exit != 0 or data["schemaVersion"] != 1:
                raise ValueError
            for key, kind in (("messages", list), ("associatedMessages", list), ("errors", list), ("unverified", int)):
                if not isinstance(data[key], kind):
                    raise TypeError
            return data
        except (ValueError, KeyError, TypeError):
            self.problems.append(f"run.dump: exit {run.exit}, no usable JSON")
            return None

    def export(self, pst):
        """(run, {file name inside the output: bytes}), or (None, None) without a PST."""
        if pst is None:
            return None, None
        folder = self._folder()
        run = execute([*self.cli, "export", "--input", str(pst), "--output", str(folder / "out")], folder)
        # An export with losses stays in its "partial" folder, which is judged all the same.
        out = next(iter([p for p in (folder / "out", *folder.glob("out.partial-*/out")) if p.is_dir()]), folder / "out")
        files = {p.relative_to(out).as_posix(): p.read_bytes() for p in sorted(out.rglob("*")) if p.is_file() and p.stat().st_size}
        # The export is a Thunderbird profile. The mail has to lie where its settings say, and nothing else beside it.
        prefs = files.pop(PREFS, None)
        beside = [name for name in files if not name.startswith(MAIL_ROOT)]
        if files and (beside or f"[ProfD]{MAIL_ROOT[:-1]}".encode() not in (prefs or b"")):
            self.problems.append(f"run.export-profile: no settings for the mail, or files beside it: {beside}")
        files = {name.removeprefix(MAIL_ROOT): data for name, data in files.items() if name not in beside}
        if not files:
            self.problems.append(f"run.export: exit {run.exit} without any mail. {self._message(run)}")
        elif prefs:
            files[PREFS] = prefs             # judged with the tag table
        return run, files

    @staticmethod
    def _message(run):
        return next((str(e.get("message")) for e in reversed(run.events) if e.get("type") == "error"), "")


# --- Judging --------------------------------------------------------------------------------------

def outcomes(run, count):
    """([outcome claimed for each message], [problems]) from the final event and the report."""
    final = run.events[-1] if run.events else {}
    claimed = final.get("outcome")
    if claimed is None:
        # Before outcomes existed, exit code 0 was the claim that everything went well.
        return ["complete" if run.exit == 0 else "failed"] * count, []
    problems, levels, unattributed = [], [0] * count, False
    if run.exit != EXIT_CODES.get(claimed):
        problems.append(f"run.convert-exit: outcome {claimed} with exit code {run.exit}")
    for issue in run.report.get("issues", []):
        number = re.fullmatch(r"message #?(\d+)", str(issue.get("itemReference", "")))
        level = ORIGINS.get(str(issue.get("origin")).lower(), 3)
        if number and 0 < int(number[1]) <= count:
            levels[int(number[1]) - 1] = max(levels[int(number[1]) - 1], level)
        elif level:
            unattributed = True
    if unattributed:
        problems.append("run.outcome: an issue names no message")
    total = OUTCOMES[max(levels, default=0)]
    if total != claimed:
        problems.append(f"run.outcome: the run claims {claimed}, its issues add up to {total}")
    return [OUTCOMES[level] for level in levels], problems


class Judge:
    def __init__(self, mode, verbose):
        self.mode, self.verbose = mode, verbose
        self.failures, self.known, self.pending, self.notices = [], [], [], []
        self.checks, self.passed, self.window = {}, 0, None

    def problem(self, text):
        self.failures.append(text)

    def read_dump(self, data, hidden_items=()):
        """The messages of a dump, or None. Everything the reader could not read is a failure, asked for or not."""
        if data is None:
            return None
        messages, found = data["messages"], len(data["errors"])
        self.notices += reader_notices(data)
        for error in data["errors"]:
            self.problem(f"run.dump-error: {error['stage']}: {error['error']}")
        names = []
        for item in data["associatedMessages"]:
            name = "/".join([*item["folder"], str(item["class"])])
            names.append(name)
            for path, text in reader_errors(item):
                found += 1
                self.problem(f"run.hidden-item: {name}: " + (f"{path}: " if path else "") + text)
            for problem in compare.hidden_item_problems(item, dict(hidden_items).get(name, {})):
                self.problem(f"run.hidden-item: {name}: {problem}")
        if sorted(names) != sorted(hidden_items):
            self.problem(f"run.hidden-items: expected {sorted(hidden_items)}, found {sorted(names)}")
        for i, message in enumerate(messages):
            for path, text in reader_errors(message):
                found += 1
                key = pst_key(message)
                self.problem(f"run.unreadable: message {i + 1} ({key.message_id or key.subject}): "
                             + (f"{path}: " if path else "") + text)
        # One error text can stand for several counted errors, but none may be counted and not shown.
        count = data["unverified"]
        if found > count or (count and not found):
            self.problem(f"run.unreadable-count: the dump counts {count} errors and shows {found}")
        return messages

    def read_export(self, run, files, folder, fixture_case=None, losses=None):
        """The messages of an export, or None. An export that is not complete fails, even with all mail in it.

        losses: {issue code: number of messages} of the known losses. The export must report these, and nothing else."""
        if run is None:
            return None
        files = dict(files or {})
        plain_tags = self._tag_table(files)
        claimed = (run.events[-1] if run.events else {}).get("outcome", "complete" if run.exit == 0 else None)
        if fixture_case is not None:
            # A native PST has one run outcome. Compare its complete issue counts separately
            # from every message-content check. A changed or fixed finding must be reviewed.
            terminal = run.events[-1] if run.events else {}
            expected = dict(exit=0, type="done", outcome="complete", issues=[], skipped=0)
            actual = dict(exit=run.exit, **{k: terminal.get(k) for k in expected if k != "exit"})
            self.add(fixture_case, [same("export.outcome", expected, actual)])
            self.finish([fixture_case])
        else:
            wanted = "incomplete" if losses else "complete-with-limitations" if plain_tags else "complete"
            issues = [dict(code=code, origin="converter", count=count) for code, count in sorted((losses or {}).items())]
            if plain_tags:  # Allowed only when there are such tags, and then it must be said.
                issues.append(dict(code="tag-without-colour", origin="destination", count=1))
                issues.sort(key=lambda i: i["code"])
            stated = run.events[-1].get("issues", []) if run.events else []
            if run.exit != EXIT_CODES[wanted] or claimed != wanted or sorted((i for i in stated if i.get("origin") != "notice"), key=lambda i: i["code"]) != issues:
                self.problem(f"run.export-outcome: exit code {run.exit}, outcome {claimed}. Expected {EXIT_CODES[wanted]}, {wanted}"
                             + (f", with {issues}, found {stated}" if issues or stated else ""))
        if not files:
            return None
        if list(files) != [folder]:
            self.problem(f"run.export-files: expected {[folder]}, found {list(files)}")
        try:
            return [message for data in files.values() for message in compare.split_mbox(data)]
        except ValueError as error:
            self.problem(f"run.export: {error}")
            return None

    def _tag_table(self, files):
        """Takes the tag table out of the files and compares it, and the settings, with the keywords of the mail.
        True when a tag has no colour, which Thunderbird cannot import."""
        keys = {key for name, data in files.items() if name != PREFS for line in re.findall(rb"(?m)^X-Mozilla-Keys:(.*)$", data) for key in line.decode("latin-1").split()}
        table, prefs = files.pop(TAG_TABLE, None), files.pop(PREFS, b"")
        try:
            tags = json.loads(table)["tags"] if table is not None else []
            settings = {(m[1], m[2]): json.loads(m[3]) for m in re.finditer(
                r'(?m)^user_pref\("mailnews\.tags\.([^".]+)\.(tag|color)", (".*")\);$', prefs.decode("utf-8"))}
            wanted = {(t["key"], what): value for t in tags for what, value in (("tag", t["name"]), ("color", t.get("color", NO_COLOUR)))}
            wrong = {t["key"] for t in tags} != keys or wanted != settings or any(
                not t["key"].startswith("cmtag") or compare.tag_name(t["key"]) != t["name"] for t in tags)
        except (ValueError, KeyError, TypeError):
            tags, wrong = [], True
        if wrong:
            self.problem("run.export-tags: the tag table does not agree with the keywords of the mail")
        return any("color" not in t for t in tags)

    def add(self, case, checks):
        self.checks.setdefault(case.name, []).extend(checks)

    def add_side(self, side, cases, results, key, check):
        """Matches one list of results to the cases. results is None when the tool gave nothing to read."""
        pairs = match([c.key for c in cases], [key(r) for r in results]) if results is not None else {}
        for i, case in enumerate(cases):
            if results is None:
                self.add(case, [compare.Check(f"{side}.message", "unverified", "present", "no output to read")])
            else:
                self.add(case, check(case, results[pairs[i]] if i in pairs else None))
        positions = [pairs[i] for i in sorted(pairs)]
        if positions != sorted(positions):
            late = next(a for a, b in zip(sorted(pairs), sorted(pairs)[1:]) if pairs[a] > pairs[b])
            self.problem(f"run.order-{side}: the messages are not in source order, first after {cases[late].name}")
        for j in range(len(results or [])):
            if j not in pairs.values():
                found = key(results[j])
                self.problem(f"run.unmatched-{side}: message {j + 1} belongs to no case "
                             f"({found.message_id or found.subject or 'no ID or subject'})")

    def add_pst(self, cases, messages, folder):
        def check(case, message):
            checks = compare.check_pst(message, case.expected)
            if message is not None:
                checks.append(same("pst.folder", folder, message.get("folder")))
            return checks
        self.add_side("pst", cases, messages, pst_key, check)

    def add_mbox(self, cases, messages):
        self.add_side("mbox", cases, messages, mbox_key,
                      lambda case, m: compare.check_mbox(case.original, m, case.expected))

    def finish(self, cases):
        """Judges everything collected. Known failures may hold {"runTime": true} for a time within the run."""
        for case in cases:
            entries = {entry["check"]: entry for entry in case.expected.get("knownFailures", [])}
            checks, unused = compare.apply_changes(self.checks.get(case.name, []), case.changes)
            self.checks[case.name] = checks
            self.failures += [f"{case.name}: unused-change:{name}" for name in unused]
            verdict = compare.judge(checks, list(entries.values()), self.mode, self.window,
                                    case.expected.get("pendingActual"))
            values = {c.id: f"expected {_brief(c.expected)}, found {_brief(c.actual)}" for c in checks
                      if c.status == "pending" and c.expected != c.actual}
            self.failures += [f"{case.name}: {error}" + (f": {values[name]}" if (name := error.partition(":")[2])
                                                         in values else "") for error in verdict.errors]
            self.known += [(entries[name]["finding"], case.name, name) for name in verdict.known]
            self.pending += [f"{case.name}: {name}" + (f": {values[name]}" if name in values else "")
                             for name in verdict.pending]
            self.passed += verdict.passed
            if self.verbose:
                print(f"{case.name}: {verdict.passed} passed, {len(verdict.errors)} failed")


def _brief(value):
    text = json.dumps(value, ensure_ascii=False)
    return text if len(text) <= 200 else text[:200] + "..."


def same(name, expected, actual):
    return compare.Check(name, "pass" if actual == expected else "fail", expected, actual)


def _attachments(messages):
    for message in messages:
        for item in message.get("attachments") if isinstance(message.get("attachments"), list) else []:
            yield item
            if isinstance(item.get("message"), dict):
                yield from _attachments([item["message"]])


def metrics(cases, mbox, pst, runs, messages):
    source, attached, attached_bytes = Counter(), 0, 0

    def visit(entity):
        nonlocal attached, attached_bytes
        for leaf in entity.leaves():
            if leaf.message:
                attached += 1
                visit(leaf.message)
                continue
            data = leaf.decoded()[0]
            source[hashlib.sha256(data).hexdigest()] += 1
            if not leaf.is_text() or leaf.name or leaf.disposition == "attachment":
                attached += 1
                attached_bytes += len(data)
    for case in cases:
        visit(compare.Entity(case.original))
    stored = [a for a in _attachments(messages or [])]
    copies = Counter(a["sha256"] for a in stored if isinstance(a.get("sha256"), str))
    own = [v for m in messages or [] for k, v in m.get("props", {}).items() if ":ContinuMail" in k]
    return {
        "inputBytes": mbox.stat().st_size,
        "outputBytes": pst.stat().st_size if pst else None,
        "decodedAttachmentBytes": attached_bytes,
        "attachmentOccurrences": {"source": attached, "pst": len(stored) if messages is not None else None},
        "unexpectedDuplicatePayloads": sum(n - source[h] for h, n in copies.items() if 0 < source[h] < n)
        if messages is not None else None,
        # Only properties we named ourselves can be told apart from Outlook's own.
        "supplementaryBytes": sum(v.get("size", 0) if isinstance(v, dict) else 2 * len(str(v)) for v in own)
        if messages is not None else None,
        "peakTemporaryDiskBytes": max((r.peak_disk for r in runs.values() if r), default=None),
        "peakMemoryBytes": {name: r.peak_memory for name, r in runs.items() if r},
    }


def returned_mails(files):
    """Every mail of the export. An empty list when there is no mbox, which the comparison of the cases reports."""
    data = (files or {}).get(FOLDER, b"")
    return originals.entries(data) if data.startswith(b"From ") else []


def run_synthetic(cases, pipeline, judge, work):
    mbox = work / FOLDER
    mbox.write_bytes(compare.join_mbox([case.original for case in cases]))
    converted, pst = pipeline.convert(mbox)
    dump = pipeline.dump(pst)
    exported, files = pipeline.export(pst)
    judge_synthetic(cases, judge, converted, dump, exported, files)
    final = exported.events[-1] if exported and exported.events else {}
    for text in signatures.problems(final.get("signatures"), [signatures.check(mail) for mail in returned_mails(files)]):
        judge.problem(f"run.synthetic: {text}")
    judge_originals(cases, judge, pipeline, mbox, converted, dump)
    return metrics(cases, mbox, pst, {"convert": converted, "export": exported}, dump and dump["messages"])


def judge_originals(cases, judge, pipeline, mbox, without, made):
    """The same mail with its originals kept: nothing else in the PST may differ, and every mail comes back as it was."""
    converted, pst = pipeline.convert(mbox, originals=True)
    dump = pipeline.dump(pst)
    run, files = pipeline.export(pst)
    data = (files or {}).get(FOLDER)
    if not (made and dump and data and len(made["messages"]) == len(dump["messages"]) == len(cases)):
        judge.problem("run.originals: the PST or the export with originals does not hold all mail")
        return
    keys = [pst_key(message) for message in dump["messages"]]
    pairs = match([case.key for case in cases], keys)
    returned = returned_mails(files)
    if len(returned) != len(cases):
        judge.problem(f"run.originals: {len(returned)} messages came back instead of {len(cases)}")
        return
    for i, case in enumerate(cases):
        if i not in pairs:
            judge.problem(f"run.originals: {case.name} is not in the PST")
            continue
        found = dump["messages"][pairs[i]]
        judge.add(case, [same("originals.kept", None, originals.problem(found, case.original)),
                         same("originals.returned", originals.digest(originals.without_state(case.original)), originals.digest(returned[pairs[i]])),
                         same("originals.rest", [], originals.differences(made["messages"][pairs[i]], found))])
    for case, one, other in zip(cases, outcomes(without, len(cases))[0], outcomes(converted, len(cases))[0]):
        judge.add(case, [same("originals.outcome", one, other)])
    judge_maildir(cases, judge, pipeline, mbox.parent / "maildir" / FOLDER, converted, dump)
    final = run.events[-1] if run.events else {}
    results = [signatures.check(mail) for mail in returned]
    for i, case in enumerate(cases):
        if i in pairs:
            judge.add(case, [same("originals.signatures", signatures.check(case.original), results[pairs[i]])])
    for text in signatures.problems(final.get("signatures"), results):
        judge.problem(f"run.originals: {text}")
    # Tags without a colour are reported in every export of this mbox.
    losses = [i for i in final.get("issues", [None]) if i is None or (i.get("origin") != "notice" and i.get("code") != "tag-without-colour")]
    if losses:
        judge.problem(f"run.originals: the export of unchanged mail reports {losses}")


UNKNOWN_READ = "{00020329-0000-0000-c000-000000000046}:ContinuMailReadStateUnknown"


def says_unread(mail):
    """Thunderbird keeps this line up to date in an mbox file only. In a file of its own "unread" proves nothing."""
    found = re.search(rb"^X-Mozilla-Status:\s*([0-9A-Fa-f]{4})\s*$", re.split(rb"\r?\n\r?\n", mail, maxsplit=1)[0], re.M)
    return bool(found) and not int(found[1], 16) & 1


def judge_maildir(cases, judge, pipeline, folder, from_mbox, made):
    """The same mail with a file for each, as Thunderbird can keep it. The PST must be the same as from an mbox file."""
    for part in ("cur", "tmp"):
        (folder / part).mkdir(parents=True)
    for i, case in enumerate(cases):
        (folder / "cur" / f"1700000000.M{i}P1Q{i}.HOST.eml").write_bytes(case.original)
    converted, pst = pipeline.convert(folder, originals=True)
    dump = pipeline.dump(pst)
    _, files = pipeline.export(pst)
    returned = returned_mails(files)
    if not dump or not len(dump["messages"]) == len(made["messages"]) == len(returned) == len(cases):
        judge.problem("run.maildir: the PST or the export does not hold all mail")
        return
    for one, other, back, case in zip(made["messages"], dump["messages"], returned, cases):
        judge.add(case, [same("maildir.kept", None, originals.problem(other, case.original)),
                         same("maildir.rest", [UNKNOWN_READ] if says_unread(case.original) else [], originals.differences(one, other)),
                         same("maildir.returned", originals.digest(originals.without_state(case.original)), originals.digest(back))])
    for case, one, other in zip(cases, outcomes(from_mbox, len(cases))[0], outcomes(converted, len(cases))[0]):
        judge.add(case, [same("maildir.outcome", one, other)])


def known_losses(cases):
    """{issue code: number of messages} that the export must report, from the known failures of the messages."""
    people = {("mbox.header[from]", "FID-011"), ("mbox.header[sender]", "FID-021")}
    losses = Counter()
    for case in cases:
        known = case.expected.get("knownFailures", [])
        losses["stored-value-unverified"] += any((k["check"], k["finding"]) in people for k in known)
    return {code: count for code, count in losses.items() if count}


def judge_synthetic(cases, judge, converted, dump, exported, files):
    judge_outcomes(cases, judge, converted, "outcome")
    judge.add_pst(cases, judge.read_dump(dump, HIDDEN_ITEMS), [FOLDER])
    judge.add_mbox(cases, judge.read_export(exported, files, FOLDER, losses=known_losses(cases)))


def judge_outcomes(cases, judge, run, name):
    claims, problems = outcomes(run, len(cases))
    for problem in problems:
        judge.problem(problem)
    for case, claim in zip(cases, claims):
        judge.add(case, [same(name, case.expected["outcome"], claim)])


def fixed_boundaries(message):
    """The message with "1", "2" and so on in every boundary that our export invented, at the same length.

    The export makes new ones in every run. Without this, no hash of an attached mail stored as a file could be recorded."""
    invented = dict.fromkeys(re.findall(rb'boundary="(=-[^"\r\n]+)"', message))
    for number, old in enumerate(invented, 1):
        message = message.replace(old, b"=-" + str(number).encode().zfill(len(old) - 2))
    return message


def second_mbox(exported):
    """What is converted again. The export itself was judged before this."""
    return compare.join_mbox([fixed_boundaries(message) for message in exported])


def run_native(source, fixture, cases, pipeline, judge):
    folder = fixture["folder"]
    mbox = pipeline.work / source.parent.name / folder
    mbox.parent.mkdir()
    index = source.with_suffix(".msf")
    if source.suffix == ".pst":
        fixture_case = (Case(f"native/{source.parent.name}/export", None, fixture, None)
                        if "knownFailures" in fixture else None)
        exported = judge.read_export(*pipeline.export(source), folder, fixture_case)
        judge.add_mbox(cases, exported)
        if exported is None:
            judge.add_pst(cases, None, [folder])
            return
        mbox.write_bytes(second_mbox(exported))
        index = None
    else:
        shutil.copyfile(source, mbox)
        index = shutil.copyfile(index, f"{mbox}.msf") if index.is_file() else None
    converted, pst = pipeline.convert(mbox, index)
    judge_outcomes(cases, judge, converted, "outcome")
    judge.add_pst(cases, judge.read_dump(pipeline.dump(pst), fixture["hiddenItems"]), [folder])
    if source.suffix == ".mbox":
        judge.add_mbox(cases, judge.read_export(*pipeline.export(pst), folder, losses=known_losses(cases)))


def main(argv=None):
    options = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    options.add_argument("--cli", required=True, help="the converter: .exe, .dll or a file without extension")
    options.add_argument("--validator", required=True, help="pst-validate with --dump")
    options.add_argument("--case", help="run one synthetic case (native fixtures always run)")
    options.add_argument("--mode", choices=["development", "release"], default="development")
    options.add_argument("--output", type=Path, default=HERE / "out", help="folder for metrics.json and results.json")
    options.add_argument("--cases", type=Path, default=HERE / "cases", help=argparse.SUPPRESS)
    options.add_argument("--native", type=Path, default=NATIVE, help=argparse.SUPPRESS)
    options.add_argument("--verbose", action="store_true", help="one line for every message")
    args = options.parse_args(argv)
    try:
        if args.case and os.environ.get("MAIL2PST_FIDELITY_REQUIRED") == "1":
            raise SetupError("MAIL2PST_FIDELITY_REQUIRED=1 needs the whole corpus, not one case")
        cli, validator = tool(args.cli), tool(args.validator)
        everything = load_cases(args.cases, None)
        cases = load_cases(args.cases, args.case) if args.case else everything
        native = load_native(args.native, everything)
        missing = [name for name in REQUIRED_NATIVE if name not in {source.parent.name for source, _, _ in native}]
        if missing and os.environ.get("MAIL2PST_FIDELITY_REQUIRED") == "1":
            raise SetupError(f"MAIL2PST_FIDELITY_REQUIRED=1 needs the native fixtures {', '.join(missing)}")
    except (SetupError, OSError, ValueError, KeyError) as error:
        print(f"Cannot start: {error}")
        return 2

    judge = Judge(args.mode, args.verbose)
    with tempfile.TemporaryDirectory(prefix="fidelity-") as folder:
        work = Path(folder)
        pipeline = Pipeline(cli, validator, work)
        started = time.time()
        measured = run_synthetic(cases, pipeline, judge, work)
        for source, fixture, members in native:
            run_native(source, fixture, members, pipeline, judge)
        # The Date header has whole seconds, so the window starts at a whole second.
        judge.window = compare.filetime(int(started)), compare.filetime(time.time())
        judge.failures = pipeline.problems + judge.failures
    if not native:
        print(f"No Outlook- or Thunderbird-created fixtures in {args.native}: those three paths did not run.")
    if missing and args.mode == "release":
        judge.problem(f"run.native: a release needs {', '.join(missing)}")
    everyone = cases + [case for _, _, members in native for case in members]
    judge.finish(everyone)

    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "metrics.json").write_text(json.dumps(measured, indent=2) + "\n", "utf-8")
    details = {name: [vars(check) for check in checks if check.status != "pass"]
               for name, checks in judge.checks.items()}
    (args.output / "results.json").write_text(json.dumps(details, indent=2, ensure_ascii=False) + "\n", "utf-8")

    notices = Counter(n if isinstance(n, str) else json.dumps(n, ensure_ascii=False) for n in judge.notices)
    for title, lines in (("Notices from the PST reader (not failures)",
                          [f"{count} x {text}" for text, count in notices.items()]),
                         ("Waiting for native evidence (not verified)", judge.pending),
                         ("Known failures", [f"{fid} {name}: {check}" for fid, name, check in sorted(judge.known)]),
                         ("Failed", judge.failures)):
        if lines:
            print(f"\n{title}: {len(lines)}")
            print("\n".join("  " + line for line in lines))
    print(f"\n{len(everyone)} messages, {judge.passed} checks passed, {len(judge.known)} known failures, "
          f"{len(judge.pending)} waiting for native evidence, {len(judge.failures)} failed. Details: {args.output}")
    return 1 if judge.failures else 0


if __name__ == "__main__":
    sys.exit(main())
