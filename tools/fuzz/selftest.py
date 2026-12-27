# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Proves that the oracle sees faults. It converts real cases, puts one fault into a copy of the result, and the fault must be found.

The case itself must be without findings first, or a fault could hide behind another one."""

import base64
import copy
import json
import random
import struct

import gen
import pipeline
from judge import APPOINTMENT, COMMON, CONTACT, KEYWORDS, TASK, Judge

HOUR = 36_000_000_000


def case():
    """One case that has everything the faults need."""
    text = {"k": "text", "sub": "plain", "text": ["one", "two æ"], "cs": "utf-8", "cte": "8bit"}

    def mail(token, **more):
        return {"id": token, "msgid": f"<{token}@example.com>", "from": [["Anna Example", f"{token}@example.com"]], "to": [["Bo Example", "bo@example.org"]], "cc": [["", "cy@example.org"]], "subject": f"{token} plan",
                "date": {"s": 1767604500, "z": 60}, "inline": True, "state": {"read": 1}, "body": text, **more}
    file = {"k": "file", "name": "a.bin", "data": {"seed": 1, "size": 500}, "disp": "attachment"}
    page = {"k": "text", "sub": "html", "text": ["shown"], "cs": "utf-8", "cte": "base64"}
    event = {"created": 1767604500, "modified": 1767604600}
    return {"generator": gen.VERSION, "seed": 0, "family": "selftest", "options": {}, "second": True, "tags": [["$label1", "Important", "#FF0000"]],
            "accounts": [{"id": "account1", "type": "none", "host": "Local Folders", "folders": [
                {"path": ["Inbox"], "mails": [mail("m1x"), mail("m2x", state={"star": 1, "tags": ["$label1"], "replied": 1}), mail("m3x", body={"k": "multi", "sub": "mixed", "parts": [page, file, {"k": "mail", "mail": mail("m4x")}]})]},
                {"path": ["Inbox", "Under"], "mails": [mail("m5x")]}, {"path": ["Empty"], "mails": []}]}],
            "calendars": [{"id": "c1", "name": "Home", "tasks": [{**event, "id": "t1x", "title": "t1x task", "due": "20300107T100000", "tz": "Europe/Copenhagen"}], "events": [
                {**event, "id": "e1x", "title": "e1x one", "start": "20300107T100000", "end": "20300107T110000", "tz": "Europe/Copenhagen", "loc": "Room", "desc": "text", "alarms": [{"s": -900}],
                 "x": [["X-NOTE", "note e1x"]], "own": {"Paid": True, "Unpaid": False, "Count": 0}, "org": {"name": "Al", "mail": "al@example.com"}, "att": [{"name": "Bo", "mail": "bo@example.org", "part": "ACCEPTED"}]},
                {**event, "id": "e2x", "title": "e2x series", "start": "20300107T100000", "end": "20300107T110000", "tz": "America/New_York", "rule": {"freq": "WEEKLY", "count": 5}, "deleted": ["20300114T100000"]}]}],
            "books": [{"key": "pab", "file": "abook.sqlite", "name": "Personal Address Book", "cards": [{"id": "k1x", "fn": "Kim k1x", "n": ["k1x", "Kim", "", "", ""], "mails": ["k1x@example.com"], "phones": [["cell", "+45 12345678"]],
                       "note": "a note", "modified": 1767604500}], "lists": [{"id": "g1x", "name": "g1x list", "members": ["k1x"]}]}],
            "searches": [{"name": "s1x read", "account": "account1", "terms": "AND (status,is,read)", "scope": [["account1", ["Inbox"]]]}]}


def item(dump, token):
    return next(m for m in dump["messages"] if token in json.dumps([m["props"].get("0x0037"), m["props"].get("0x3001")]))


def later(message, key, by=HOUR):
    message["props"][key] = str(int(message["props"][key]) + by)


def duplicate(dump, plain):
    """The number of mails stays right."""
    messages = dump["messages"]
    messages[messages.index(item(dump, "m2x"))] = copy.deepcopy(item(dump, "m1x"))


def swap(dump, plain):
    a, b = item(dump, "m1x"), item(dump, "m5x")
    a["folder"], b["folder"] = b["folder"], a["folder"]


def gone(token):
    return lambda dump, plain: dump["messages"].remove(item(dump, token))


def value(token, key, new):
    def change(dump, plain):
        item(dump, token)["props"][key] = new
    return change


def clock(token, key):
    return lambda dump, plain: later(item(dump, token), key)


def byte_in_file(dump, plain):
    file = next(a for a in item(dump, "m3x")["attachments"] if a["method"] == 1)
    file["sha256"] = "0" * 64


def without(token, key):
    def change(dump, plain):
        del item(dump, token)["props"][key]
    return change


def inside(dump, plain):
    next(a for a in item(dump, "m3x")["attachments"] if a["method"] == 5)["message"]["props"]["0x0037"] = "other"


def one_date_back(dump, plain):
    """The deleted date of the series is in it again."""
    entry = item(dump, "e2x")["props"][APPOINTMENT + "0x8216"]
    data = base64.b64decode(entry["base64"])
    at = 22 + 4 + 12                    # after the header, the weekdays, and end, count and first weekday
    count = struct.unpack_from("<I", data, at)[0]
    assert count == 1
    entry["base64"] = base64.b64encode(data[:at] + bytes(4) + data[at + 8:]).decode()


def folder_gone(dump, plain):
    plain["folders"] = [f for f in plain["folders"] if f["path"][-1] != "Empty"]


FAULTS = [
    ("a mail replaced by a copy of another", duplicate, "mail.present"),
    ("two mails in each other's folder", swap, "mail.folder"),
    ("a mail gone", gone("m5x"), "mail.present"),
    ("one byte in a file", byte_in_file, "mail.file.bytes"),
    ("the date of a mail one hour later", clock("m1x", "0x0039"), "mail.sent"),
    ("another text", value("m1x", "0x1000", "one\r\ntwo"), "mail.text"),
    ("another subject", value("m1x", "0x0037", "m1x plans"), "mail.subject"),
    ("an attached mail with another subject", inside, "attached.subject"),
    ("the star gone", without("m2x", "0x1090"), "mail.star"),
    ("the tag gone", without("m2x", KEYWORDS), "mail.tags"),
    ("an unread mail that is read", value("m2x", "0x0E07", 1), "mail.read"),
    ("the original gone", without("m1x", "0x6610"), "mail.original"),
    ("a receiver gone", lambda d, p: item(d, "m1x")["recipients"].pop(), "mail.cc"),
    ("an empty folder gone", folder_gone, "folder.present"),
    ("an event one hour later", clock("e1x", APPOINTMENT + "0x820D"), "event.dates"),
    ("an event gone", gone("e1x"), "event.present"),
    ("a deleted date back in a series", one_date_back, "event.dates"),
    ("the reminder off", value("e1x", COMMON + "0x8503", False), "event.reminder"),
    ("a person of an event gone", lambda d, p: item(d, "e1x")["recipients"].clear(), "event.people"),
    ("an unknown property gone", without("e1x", "{00020329-0000-0000-c000-000000000046}:Thunderbird: X-NOTE"), "event.value"),
    ("a No of an event gone", without("e1x", "{00020329-0000-0000-c000-000000000046}:Unpaid"), "event.own"),
    ("a task due on another day", lambda d, p: later(item(d, "t1x"), TASK + "0x8105", 24 * HOUR), "task.due"),
    ("a task that is done", value("t1x", TASK + "0x811C", True), "task.done"),
    ("a contact with another address", value("Kim", CONTACT + "0x8083", "k2x@example.com"), "contact.email"),
    ("a contact gone", gone("Kim"), "contact.number"),
    ("a mail that nobody wrote", lambda d, p: d["messages"].append({**copy.deepcopy(item(d, "m1x")), "props": {**item(d, "m1x")["props"], "0x0065": "zz@example.com"}}), "mail.extra"),
    ("a value that the reader cannot read", value("m1x", "0x1042", {"error": "made by the test"}), "reader.value"),
]


class Meddler:
    """The tools, with a converter that changes what it reads."""

    def __init__(self, tools, touch):
        self.tools, self.touch = tools, touch

    def __getattr__(self, name):
        return getattr(self.tools, name)

    def convert(self, folder, *rest, **more):
        done = self.tools.convert(folder, *rest, **more)
        if folder.name == "convert":
            self.touch(folder.parent / "profile")
        return done


class After:
    """The programs, with something that happens at the end of one command."""

    def __init__(self, tools, command, folder, act):
        self.tools, self.command, self.folder, self.act = tools, command, folder, act

    def __getattr__(self, name):
        own = getattr(self.tools, name)
        if name != self.command:
            return own

        def call(work, *rest, **more):
            done = own(work, *rest, **more)
            if work.name == self.folder:
                done = self.act(work, done) or done
            return done
        return call


def untouched_faults(tools, work):
    """Every command that changes the source, leaves a folder behind or meets an exception must be found. So must a database that is read without its journal."""
    failed = 0
    write = lambda folder, done: (folder.parent / "profile" / "new.tmp").write_text("x") and None
    leave = lambda folder, done: (folder / "temp" / ("m2p-abk-" + "0" * 32)).mkdir()

    def lose(folder, done):
        shown = json.loads(done.stdout)
        shown["skipped"] = [{"reason": "This message could not be converted (ArgumentException)."}]
        done.stdout = json.dumps(shown)

    def loose(folder, done):
        return done[0], done[1], [*done[2], folder / "out" / "loose.pst"]
    one = case()
    # The stop is a cancel, and not a kill, which would have no result to look at.
    one["seed"] = next(n for n in range(99) if random.Random(f"stop/{n}").choice(["cancel", "cancel", "kill"]) == "cancel")
    for command, folder in (("convert", "convert"), ("discover", "discover"), ("scan", "scan"), ("convert", "stopped")):
        for what, act, wanted in (("writes into the source", write, "source.unchanged"), ("leaves a folder behind", leave, "temp.left")):
            other = pipeline.Case(one, work, After(tools, command, folder, act))
            other.run()
            failed += told(f"{folder} {what}", wanted, other.judge.findings)
    for what, command, folder, act, wanted in (("a mail that meets an exception", "scan", "scan", lose, "scan.mail"), ("a file that a stopped run does not name", "convert", "stopped", loose, "stopped.outputs")):
        other = pipeline.Case(one, work, After(tools, command, folder, act))
        other.run()
        failed += told(what, wanted, other.judge.findings)
    return failed


def told(name, wanted, findings):
    hit = any(f.check == wanted for f in findings)
    print(f"{'ok  ' if hit else 'FAIL'} {name}: {wanted}{'' if hit else ' was not found, only ' + str(sorted({f.check for f in findings}))}")
    return not hit


def main(tools, work):
    one = pipeline.Case(case(), work / "selftest", tools)
    result = one.run()
    bad = [f["key"] for f in result["findings"]]
    print(f"{'ok  ' if not bad else 'FAIL'} the case without a fault: {sum(result['passed'].values())} checks {bad or ''}")
    failed = len(bad)

    def report(name, wanted, findings):
        nonlocal failed
        hit = any(f.check == wanted for f in findings)
        failed += not hit
        print(f"{'ok  ' if hit else 'FAIL'} {name}: {wanted}{'' if hit else ' was not found, only ' + str(sorted({f.check for f in findings}))}")

    def fresh():
        judge = Judge()
        judge.codes, judge.losses, judge.outcome, judge.named, judge.damaged_report = one.judge.codes, one.judge.losses, one.judge.outcome, one.judge.named, False
        return judge
    for name, change, wanted in FAULTS:
        dump, plain = copy.deepcopy(one.dumped)
        change(dump, plain)
        again = pipeline.Case(one.case, one.work, tools)
        again.written, again.judge = one.written, fresh()
        again.judge.reader(dump, plain)
        again.values(one.case, one.written, [], dump, plain)
        report(name, wanted, again.judge.findings)
    # The way back.
    export = pipeline.read_export(next(p for p in [work / "selftest" / "export" / "out", *(work / "selftest" / "export").glob("out.partial-*/out")] if p.is_dir()))
    inbox = ("Local Folders", "Inbox")
    for name, change, wanted in (
            ("one byte in an exported mail", lambda f: f[inbox].__setitem__(0, f[inbox][0].replace(b"one", b"One")), "export.bytes"), ("an exported mail gone", lambda f: f[inbox].pop(), "export.count"),
            ("an exported folder gone", lambda f: f.pop(("Local Folders", "Inbox", "Under")), "export.folder"), ("the star gone in the export", lambda f: f[inbox].__setitem__(1, f[inbox][1].replace(b"Status: 0006", b"Status: 0002")), "export.state")):
        found = copy.deepcopy(export)
        change(found)
        judge = fresh()
        judge.returned(one.written.mails, found, True)
        report(name, wanted, judge.findings)
    # The report and the run.
    run, text, psts = tools.convert(work / "selftest" / "again", one.work / "profile")
    for name, change, wanted in (
            ("a report without its issues", lambda r, t: t.update(issues=[]), "convert.report-agrees"), ("no report", None, "convert.report"), ("another exit code", lambda r, t: setattr(r, "code", 4), "convert.exit"),
            ("a run that was stopped", lambda r, t: setattr(r, "timed_out", True), "convert"), ("a run without a last line", lambda r, t: r.events.clear(), "convert.exit"),
            ("a crash", lambda r, t: (setattr(r, "code", 134), r.events.clear()), "convert")):
        changed, said = copy.deepcopy(run), copy.deepcopy(text)
        if change:
            change(changed, said)
        judge = Judge()
        judge.run(changed, said if change else None, psts)
        report(name, wanted, judge.findings)
    judge = Judge()
    judge.run(run, text, psts)
    judge.losses.add("made-up-code")
    judge.alarms(pipeline.reasons(one.case, one.written))
    report("an issue without a reason", "report.issue", judge.findings)
    for name, touch in (("a changed file in the source", lambda root: (root / "prefs.js").open("a").write("//\n")), ("a new file in the source", lambda root: (root / "new.tmp").write_text("x")),
                        ("a deleted file in the source", lambda root: next(root.rglob("*.msf")).unlink())):
        other = pipeline.Case(case(), work / "touched", Meddler(tools, touch))
        other.run()
        report(name, "source.unchanged", other.judge.findings)
    failed += untouched_faults(tools, work / "touched")
    print(f"\n{failed} faults were not found." if failed else "\nEvery fault was found.")
    return 1 if failed else 0
