# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""One case from the profile to the findings."""

import json
import re
import shutil
import sqlite3
import time
from collections import Counter
from pathlib import Path

import mailgen
import tbprofile
import untouched
from judge import Finding, Judge, is_mail, token_of

MEMORY_LIMIT = 700 << 20            # The cases are small. A run normally needs about 100 MB.
CALENDAR_ITEMS = {"values-in-user-fields", "category-color-approximated", "category-color-conflict"}


def attached(facts):
    for file in facts["files"]:
        if "mail" in file:
            yield file["mail"]
            yield from attached(file["mail"])


def reasons(case, written):
    """The issue codes that this case may have, each for something that is really in it."""
    may, tags = set(), {k: (n, c) for k, n, c in case.get("tags", [])}
    mails = [*written.mails, *({"facts": inner, "state": {}, "tags": []} for m in written.mails for inner in attached(m["facts"]))]
    for m in mails:
        f, state = m["facts"], m["state"] or {}
        if state.get("tags"):
            may.add("category-color-approximated")
            if any(t != t.translate(mailgen.CATEGORY) for t in m["tags"]):
                may.add("category-name-changed")
            if any(len(t) > 255 for t in m["tags"]):
                may.add("category-name-unsupported")
        if state.get("replied") and state.get("forwarded"):
            may.add("forwarded-mark-hidden")
        if state.get("deleted"):
            may.add("deleted-mail-excluded" if case["options"].get("dropExpunged") else "deleted-mail-kept")
        if len(f["from"]) > 1:
            may.add("additional-from")
        if len(f["subject"].encode("utf-16-le")) // 2 > 253:
            may.add("subject-shown-shortened")
        if m["state"] is None:
            may |= {"read-state-missing", "msf-missing", "folder-index-missing"}
        if any(x.startswith("date:zone:") for x in f["features"]):
            may.add("date-zone-uncertain")
        if any(x in ("nameform:8bit", "charset:big5-extended") for x in f["features"]):
            may.add("charset-guessed")
    for folder in (f for a in case.get("accounts", []) for f in a["folders"]):
        if not folder.get("msf", True):
            may |= {"msf-missing", "read-state-missing", "folder-index-missing", "folder-list-missing", "profile-folder-name-may-differ", "profile-folder-name-unverified"}
    if case.get("searches"):
        may.add("saved-search-kept")
        if any("(tag," in s["terms"] for s in case["searches"]):
            may.add("saved-search-not-restorable")
    for item in written.events + written.tasks:
        f = item["facts"]
        may |= {"values-in-user-fields"}
        if f["cats"]:
            may |= {"category-color-approximated", "category-color-conflict"}
        if f["series"]:
            may |= {"recurrence-split", "recurrence-end-added", "occurrence-separate"}
        if f.get("alone"):
            may.add("task-completed-recurrence")
        if f["alarms"] > 1:
            may.add("alarms-truncated")
        if f["series"] and (f.get("longReminder") or f.get("movedReminder")):
            may.add("reminder-clock-change")        # more dates around a clock change than a series has room for
        if "links" in f["features"]:
            may |= {"calendar-remote-link", "attachment-link-not-openable"}
        if "zone:floating" in f["features"] and "allday" not in f["features"]:
            may.add("event-floating-time")
        if "att" in f["features"]:
            may.add("attendee-duplicate-omitted")
        if "status" in f["features"]:
            may |= {"event-cancelled", "task-cancelled"}
        if f["series"]:
            may.add("seconds-rounded")
    if written.contacts:
        may.add("values-in-user-fields")
    if any(m[1] is None for g in written.groups for m in g["members"]):
        may.add("group-member-missing")
    return may


def read_export(root):
    """{folder names: [mail as it is in the mbox]} of an exported profile. The real name of a folder is in its index."""
    top = root / "Mail" / "ContinuMail"
    found = {}

    def walk(place, path):
        for file in sorted(place.iterdir()):
            if file.is_dir() or file.suffix == ".msf" or file.name.startswith("."):
                continue
            name, msf = file.name, file.with_name(file.name + ".msf")
            if msf.is_file():
                text = msf.read_bytes().decode("latin-1")
                if "searchStr" in text and "searchFolderUri" in text:
                    continue
                name = index_value(text, "folderName") or name
            data, mails = file.read_bytes(), []
            for line in re.findall(rb"[^\n]*\n|[^\n]+", data):
                if line.startswith(b"From "):
                    mails.append([])
                elif mails:
                    mails[-1].append(line[1:] if re.match(rb">+From ", line) else line)
            found[(*path, name)] = [b"".join(m[:-1] if m and not m[-1].strip() else m) for m in mails]
            below = file.with_name(file.name + ".sbd")
            if below.is_dir():
                walk(below, (*path, name))
    if top.is_dir():
        walk(top, ())
    return found


def index_value(text, name):
    """One value of an index, read without a Mork parser: the last cell of that column, in the text or in the dictionary."""
    column = re.search(rf"\(([0-9A-F]+)={name}\)", text)
    if not column:
        return None
    cells = re.findall(rf"\(\^{column[1]}(?:=((?:\\.|[^)\\])*)|\^([0-9A-F]+))\)", text, re.S)
    if not cells:
        return None
    direct, reference = cells[-1]
    if reference:
        values = re.findall(rf"\({reference}\s*=((?:\\.|[^)\\])*)\)", text, re.S)
        direct = values[-1] if values else ""
    direct = re.sub(r"\\\r?\n", "", direct)
    raw = re.sub(r"\\(.)|\$([0-9A-Fa-f]{2})", lambda m: m[1] if m[1] else chr(int(m[2], 16)), direct, flags=re.S)
    return raw.encode("latin-1", "replace").decode("utf-8", "replace")


def options_of(case, written, profile):
    o = case["options"]
    if "keepOriginals" not in o or case.get("template"):
        plain = {k: v for k, v in o.items() if k in ("dropExpunged", "junkHandling", "keepOriginals")}
        return profile, ({**plain, "outputs": [{"name": "case"}]} if plain else None)
    return None, {**o, "profilePath": str(profile), "outputs": [{"name": "case", "sources": written.sources}]}


class Case:
    def __init__(self, case, work, tools):
        self.case, self.work, self.tools, self.judge = case, work, tools, Judge()
        self.memory, self.commands, self.seconds = 0, [], 0.0

    def measured(self, name, run):
        self.memory = max(self.memory, run.memory or 0)
        if (run.memory or 0) > MEMORY_LIMIT:
            self.judge.find("memory", name, "over-limit", expected=MEMORY_LIMIT, actual=run.memory)

    def run(self):
        started = time.monotonic()
        shutil.rmtree(self.work, ignore_errors=True)
        self.work.mkdir(parents=True)
        try:
            self.steps()
        finally:
            self.seconds = time.monotonic() - started
        return self.result()

    def result(self):
        j = self.judge
        return {"findings": [f.data() for f in j.findings], "passed": dict(j.passed), "notRun": dict(j.not_run), "excused": dict(j.excused), "issues": dict(j.codes),
                "outcome": getattr(j, "outcome", None), "seconds": round(self.seconds, 2), "memory": self.memory}

    def steps(self):
        case, j, profile = self.case, self.judge, self.work / "profile"
        written = self.written = tbprofile.write(case, profile)
        harm = tbprofile.damage(case, profile)
        source, config = options_of(case, written, profile)
        started = time.monotonic()
        with untouched.watch(j, profile, self.work / "convert", "convert"):
            run, report, psts = self.tools.convert(self.work / "convert", source, config)
        self.measured("convert", run)
        # Here, before the way back and the damage check open files of the profile themselves.
        untouched.others(case, self.tools, j, profile, self.work, time.monotonic() - started)
        if not j.run(run, report, psts):
            j.not_run["everything"] += 1
            return
        if len(psts) != 1:
            j.find("report", "convert.output", f"{len(psts)}-files", expected=1, actual=len(psts))
            return
        dump, plain = self.tools.dump(psts[0], self.work / "dump")
        if not j.reader(dump, plain):
            j.not_run["everything"] += 1
            return
        self.dumped = dump, plain
        self.values(case, written, harm, dump, plain)
        if dump["messages"] and not case.get("oneWay"):
            self.way_back(psts[0], dump, harm)

    def values(self, case, written, harm, dump, plain):
        """Every value of the case against the PST."""
        j, options = self.judge, case["options"]
        messages = dump["messages"]
        if harm:
            return self.damaged(written, harm, messages)
        junk = "Junk Email" if options.get("junkHandling") == "Folder" else None
        keep_deleted = not options.get("dropExpunged")
        j.mails(written.mails, messages, keep_deleted, options.get("keepOriginals", True), junk)
        j.events(written.events, messages)
        j.tasks(written.tasks, messages)
        j.contacts(written.contacts, written.groups, messages)
        wanted = Counter({path: 0 for path in ((root_of(p[0], case), *p[1:]) for p in written.folders)})
        for m in written.mails:
            state = m["state"] or {}
            if state.get("deleted") and not keep_deleted:
                continue
            wanted[(junk,) if junk and state.get("junk") else tuple(m["folder"])] += 1
        for thing in [*written.contacts, *written.groups]:
            wanted[("Contacts", thing["book"])] += 1
        several = {("Calendars", e["calendar"]) for e in written.events} | {("Tasks", t["calendar"]) for t in written.tasks}
        j.folders(wanted, several, plain, dump)
        j.alarms(reasons(case, written))
        # What is in the PST and in no fact is made up.
        known = {i["facts"]["id"] for i in written.events + written.tasks}
        for m in messages:
            if (m["class"] or "").startswith(("IPM.Appointment", "IPM.Task")) and token_of(m["props"]) not in known:
                j.find("extra", "item.extra", "not-in-source", item=token_of(m["props"]), actual=m["class"])

    def damaged(self, written, harm, messages):
        """Damage in one place may not harm anything in another place without a word."""
        j = self.judge
        touched = {}
        for h in harm:
            touched.setdefault(h["file"], []).append(h)
        gone = self.case["options"].get("dropExpunged")
        whole = [m for m in written.mails if intact(m, touched.get(m["file"], [])) and not (gone and (m["state"] or {}).get("deleted"))]
        settings = any(name.endswith(("prefs.js", ".msf")) for name in touched)
        for m in whole:
            m["state"] = None if settings or m["file"] in touched else m["state"]
        found = [m for m in messages if is_mail(m)]
        if settings or self.case["options"].get("junkHandling"):
            for m in found:
                m["folder"] = []
            whole = [{**m, "folder": []} for m in whole]
        sub = Judge()
        sub.codes, sub.outcome, sub.named, sub.damaged_report = j.codes, j.outcome, j.named, j.damaged_report
        sub.mails(whole, found, True, None)
        for finding in sub.findings:
            if finding.kind == "silent-loss" or (finding.kind == "named-elsewhere" and finding.check != "mail.present" and not settings):
                j.findings.append(finding)
        j.passed.update({"damage." + k: v for k, v in sub.passed.items()})
        for name, letter, rows in (("calendar-data/local.sqlite", "e", written.events), ("calendar-data/local.sqlite", "t", written.tasks)):
            readable = rows_of(self.work / "profile" / name, "cal_events" if letter == "e" else "cal_todos") if rows else None
            tokens = {token_of(m["props"]) for m in messages}
            for row in rows:
                f = row["facts"]
                if readable is not None and f["id"] in readable and f["title"] == readable[f["id"]] and not j.damaged_report:
                    j.same("damage.item", True, f["id"] in tokens, {"id": f["id"], "features": ["damage"]}, change="missing")

    def way_back(self, pst, dump, harm):
        case, j, written = self.case, self.judge, self.written
        run, out = self.tools.export(pst, self.work / "export")
        self.measured("export", run)
        if not j.run(run, None if out is None else {"issues": run.final.get("issues", []), "outcome": run.final.get("outcome")}, [out], "export"):
            return
        found = read_export(out) if out else {}
        # The export reads its own files again and says when one does not hold what the PST has. The PST is one of the converter, so this never has to be.
        failed = sum(i["count"] for i in run.final.get("issues", []) if i["code"] == "readback-mismatch")
        j.same("export.readback", 0, failed, {}, change="mismatch", kind="false-alarm")
        for name, kinds in (("contacts", ("IPM.Contact", "IPM.DistList")), ("appointments", ("IPM.Appointment",)), ("tasks", ("IPM.Task",))):
            there = sum((m["class"] or "").startswith(kinds) for m in dump["messages"])
            back = run.final.get(name + "Exported") or 0
            # Items that the import made of one series are one again, so there can be fewer, but never none. The readback above compares what they say.
            j.same("export." + name, True, back == there or name != "contacts" and 0 < back < there, {}, change="other-number")
        if harm:
            self.lines(harm, found)
            return
        options = case["options"]
        junk = options.get("junkHandling") == "Folder"
        j.returned(written.mails, found, options.get("keepOriginals", True), junk, not options.get("dropExpunged"))
        self.searches(out)
        if case.get("second"):
            again, report, psts = self.tools.convert(self.work / "second", out)
            self.measured("second", again)
            outcome, codes = j.outcome, j.codes
            if j.run(again, report, psts, "second") and len(psts) == 1:
                dump2, plain2 = self.tools.dump(psts[0], self.work / "dump2")
                if j.reader(dump2, plain2):
                    j.second_pst(dump["messages"], dump2["messages"], case["options"].get("keepOriginals", True))
                    if not harm:
                        j.second_items(written.events + written.tasks, dump2["messages"])
                    self.third(psts[0], found)
            j.outcome, j.codes = outcome, codes
        else:
            j.not_run["second"] += 1

    def third(self, pst, first):
        run, out = self.tools.export(pst, self.work / "third")
        if out is None:
            self.judge.find("crash", "third", "no-output", actual=run.final)
            return
        second = read_export(out)
        for path, mails in first.items():
            if mails:
                self.judge.same("third.bytes", mails, second.get(path), {"id": "/".join(path)}, change="differs" if path in second else "folder-missing", kind="round-trip")

    @staticmethod
    def without_deleted(data):
        """The user wanted deleted mail left out. A mail with the mark of one that is not deleted in its text holds that one too, and stays."""
        kept = []
        for mail in re.split(rb"(?m)^(?=From )", data):
            marks = [int(m, 16) & 8 for m in re.findall(rb"(?m)^X-Mozilla-Status: ([0-9a-fA-F]{4})\r?$", mail)]
            second = len(re.findall(rb"(?m)^X-Mozilla-Status2: ", mail))        # the first one can be damaged
            if not marks or not all(marks) or second > len(marks):
                kept.append(mail)
        return b"".join(kept)

    def lines(self, harm, found):
        """Every line of a damaged mbox must be in some mail, whatever became of the mails."""
        if self.judge.damaged_report:
            return
        back = Counter()
        for mails in found.values():
            for mail in mails:
                back.update(line.rstrip(b"\r") for line in mail.split(b"\n"))
        for name in {h["file"] for h in harm if (self.work / "profile" / h["file"]).suffix not in (".msf", ".js", ".sqlite", ".dat")}:
            data = (self.work / "profile" / name).read_bytes()
            if self.case["options"].get("dropExpunged"):
                data = self.without_deleted(data)
            mine = Counter(re.sub(rb"^>(>*From )", rb"\1", line.rstrip(b"\r")) for line in data.split(b"\n") if not line.startswith(b"From ") and not line.lower().startswith(b"x-mozilla-"))
            lost = mine - back
            lost = Counter({k: v for k, v in lost.items() if k.strip()})
            self.judge.same("damage.lines", 0, sum(lost.values()), {"id": name, "features": sorted({h["op"] for h in harm})}, change="lines-lost")

    def searches(self, out):
        wanted = self.written.searches
        if not wanted:
            return
        top = out / "Mail" / "ContinuMail"
        found = {}
        for msf in top.rglob("*.msf"):
            text = msf.read_bytes().decode("latin-1")
            if index_value(text, "searchFolderUri"):
                found[index_value(text, "folderName") or msf.stem] = (index_value(text, "searchStr"), len((index_value(text, "searchFolderUri") or "").split("|")))
        for s in wanted:
            facts = {"id": s["name"].split()[0], "features": ["search"]}
            if s["name"] not in found:
                self.judge.same("search.present", "present", "missing", facts, change="missing")
                continue
            terms = re.sub(r"\(tag,contains,[^)]*\)", "(tag)", s["terms"])
            self.judge.same("search.terms", terms, re.sub(r"\(tag,contains,[^)]*\)", "(tag)", found[s["name"]][0] or ""), facts)
            self.judge.same("search.scope", len(s["scope"]), found[s["name"]][1], facts, change="other-scope")


def root_of(name, case):
    return next((tbprofile.account_directory(a).split("/")[-1] for a in case.get("accounts", []) if tbprofile.account_name(a) == name), name)


def intact(mail, harm):
    start, end = mail["span"]
    if not harm:
        return True
    first = min(h["at"] for h in harm)
    if end < first:                  # not the mail that ends where the damage begins
        return True
    if len(harm) > 1:
        return False
    h = harm[0]
    return h["op"] in ("flip", "noise", "zero", "remove") and start > h["at"] + h["size"]


def rows_of(path, table):
    """{id: title} that SQLite itself can still read, or None."""
    try:
        db = sqlite3.connect(f"file:{path.as_posix()}?mode=ro", uri=True)
        try:
            return dict(db.execute(f"SELECT id, title FROM {table}").fetchall())
        finally:
            db.close()
    except (sqlite3.Error, TypeError, ValueError):
        return None


def write_json(path, value):
    path = Path(path)
    path.with_name(path.name + ".new").write_text(json.dumps(value, indent=1, ensure_ascii=False) + "\n", "utf-8", newline="\n")
    put(path.with_name(path.name + ".new"), path)


def put(new, path):
    """Windows refuses this for a moment when another program is reading the old file."""
    for wait in (0.1, 0.5, 2, 5, None):
        try:
            new.replace(path)
            return
        except PermissionError:
            if wait is None:
                raise
            time.sleep(wait)


__all__ = ["Case", "Finding", "write_json", "read_export", "index_value"]
