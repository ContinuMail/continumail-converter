# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Compares what the independent reader finds in a PST with the facts of the generator.

Three rules. A value that differs is a finding, unless the report of the run names that kind of loss. An issue in the
report without a reason in the case is a finding too. A check that could not run is counted as not run, never as passed.
"""

import base64
import datetime
import email
import email.policy
import re
import sys
from collections import Counter
from pathlib import Path

import mailgen
import pimgen
import recur

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "fidelity"))
import compare  # noqa: E402
import originals  # noqa: E402

KEYWORDS = "{00020329-0000-0000-c000-000000000046}:Keywords"
PUBLIC = "{00020329-0000-0000-c000-000000000046}:"
APPOINTMENT, COMMON, TASK, CONTACT = ("{%s-0000-0000-c000-000000000046}:" % n for n in ("00062002", "00062008", "00062003", "00062004"))
EXITS = {"complete": (0,), "complete-with-limitations": (0,), "source-damaged": (3,), "incomplete": (4,)}
HOURS_EAST = (1, 2)             # of Greenwich, in the zone of tools.ZONE
MADE_ID = re.compile(r"image\d+@generated\.continumail")

# Which issue codes explain a difference in which check. An asterisk ends a prefix.
EXPLAINED = {
    "mail.sent": {"date-unreadable", "date-out-of-range"},
    "mail.from": {"additional-from", "address-changed"},
    "mail.file.name": {"attachment-name-changed"},
    "mail.file.type": {"attachment-type-fallback"},
    "mail.read": {"read-state-missing", "msf-missing", "msf-read-failed", "folder-index-missing"},
    "mail.replied": {"forwarded-mark-hidden", "msf-missing", "folder-index-missing"},
    "mail.star": {"msf-missing", "folder-index-missing"},
    "mail.tags": {"msf-missing", "folder-index-missing", "category-color-conflict"},
    "event.dates": {"recurrence-end-added", "recurrence-cut-short"},
    "event.reminder": {"alarms-truncated", "reminder-after-start", "reminder-at-fixed-time"},
    "event.people": {"attendee-duplicate-omitted"},
}
# Issues that need a reason in the case: a function of the facts, or True when any case may have them.
PIM_ISSUES = {"values-in-user-fields", "recurrence-split", "recurrence-end-added", "occurrence-separate", "event-floating-time", "alarms-truncated",
              "seconds-rounded", "reminder-at-fixed-time", "calendar-remote-link", "event-cancelled", "calendar-local-link",
              "contact-birthday-without-year", "reminder-after-start", "task-recurrence-from-start"}


GENERAL = {"values-in-user-fields", "category-color-approximated", "category-color-conflict"}      # they say nothing about a single value


class Finding:
    def __init__(self, kind, check, change, item="", features=(), expected=None, actual=None):
        self.kind, self.check, self.change, self.item, self.features = kind, check, change, item, sorted(features)
        self.expected, self.actual = around(expected, actual)

    @property
    def key(self):
        return f"{self.kind}|{self.check}|{self.change}"

    def data(self):
        return {**vars(self), "key": self.key}


def brief(value):
    text = value if isinstance(value, str) else repr(value)
    return text if len(text) <= 400 else text[:400] + f"... ({len(text)})"


def around(expected, actual):
    """Both values, from a little before the first difference when they are long."""
    a, b = (v if isinstance(v, str) else repr(v) for v in (expected, actual))
    at = next((i for i, (x, y) in enumerate(zip(a, b)) if x != y), 0)
    start = max(0, at - 60) if max(len(a), len(b)) > 300 else 0
    return tuple(("..." if start else "") + brief(v[start:]) for v in (a, b))


class Judge:
    def __init__(self):
        self.findings, self.passed, self.not_run, self.excused = [], Counter(), Counter(), Counter()
        self.codes = Counter()

    def find(self, kind, check, change, **more):
        self.findings.append(Finding(kind, check, change, **more))

    def same(self, check, expected, actual, facts, change=None, kind="silent-loss"):
        """One comparison. The report can explain a difference, but only with a code that means this value."""
        if isinstance(expected, str) and "\0" in expected and self.codes["control-characters-hidden"]:
            expected = expected.replace("\0", "")          # with_nul looks for the text as it was
        if expected == actual:
            self.passed[check] += 1
            return True
        codes = EXPLAINED.get(check, set())
        named = self.named.get(facts.get("ref"), set()) | self.named.get(None, set())
        if codes & (named if "ref" in facts else set(self.codes)):
            self.excused[check] += 1
            return False
        if kind == "silent-loss" and self.named.get(facts.get("ref"), set()) - GENERAL:
            kind = "named-elsewhere"                # The report says something about this mail, but not this.
        self.find(kind, check, change or how(expected, actual), item=facts.get("id", ""), features=facts.get("features", ()), expected=expected, actual=actual)
        return False

    damaged_report = False       # Set when the outcome already says that something is missing.
    named = {}                   # {(folder, number of the mail in it): codes}, and under None those that name no mail

    # --- The run ----------------------------------------------------------------------------------

    def run(self, run, report, psts, name="convert", needs_pst=True):
        """Whether the run gave something to judge. Crashes, hangs and reports that contradict themselves are findings."""
        if run.timed_out:
            self.find("hang", name, "timeout", expected="an end", actual="stopped after the time limit")
            return False
        final = run.final
        if final.get("type") == "error" or run.code not in (0, 2, 3, 4):
            text = final.get("message") or (run.stderr.strip().splitlines() or [""])[0]
            shape = re.search(r"\(?(\w+Exception)\)?", text) or re.search(r"\b(\w+Exception)\b", run.stderr)
            self.find("crash", name, shape[1] if shape else f"exit-{run.code}", expected="a result", actual=f"exit {run.code}: {text}")
            return False
        if "Unhandled exception" in run.stderr:
            self.find("crash", name, "unhandled", actual=run.stderr)
        outcome = final.get("outcome")
        self.same(f"{name}.exit", True, run.code in EXITS.get(outcome, ()), {}, change=f"{outcome}-exit-{run.code}", kind="report")
        if report is None:
            self.find("report", f"{name}.report", "missing", expected="a report", actual=final.get("report"))
        else:
            said = Counter()
            for issue in report.get("issues", []):
                said[issue["code"]] += issue.get("count") or 1
            told = Counter()
            for issue in final.get("issues", []):       # a code is there once for each origin
                told[issue["code"]] += issue["count"]
            self.same(f"{name}.report-agrees", told, said, {}, change="counts", kind="report")
            self.same(f"{name}.report-outcome", outcome, report.get("outcome"), {}, kind="report")
        if name == "convert":
            self.codes = Counter({i["code"]: i["count"] for i in final.get("issues", [])})
            self.losses = {i["code"] for i in final.get("issues", []) if i["origin"] != "notice"}
            self.outcome = outcome
            self.named = {}
            names = {source["reference"]: source["name"] for source in (report or {}).get("sources", [])}
            for issue in (report or {}).get("issues", []):
                number = re.fullmatch(r"message #(\d+)", issue.get("itemReference") or "")
                if number:
                    self.named.setdefault((names.get(issue["sourceReference"]), int(number[1])), set()).add(issue["code"])
                else:
                    self.named.setdefault(None, set()).add(issue["code"])
                    self.named.setdefault((names.get(issue["sourceReference"]), None), set()).add(issue["code"])
            self.damaged_report = outcome in ("source-damaged", "incomplete")
        if needs_pst and not psts:
            self.find("report", f"{name}.output", "missing", expected="a PST", actual=f"exit {run.code}, no file")
            return False
        return True

    def reader(self, dump, plain):
        if dump is None or plain is None:
            self.not_run["reader"] += 1
            self.find("unreadable", "reader", "no-output", expected="JSON of the reader", actual=None)
            return False
        for error in dump["errors"]:
            self.find("unreadable", "reader." + error["stage"], "error", actual=error["error"])
        for item in dump["messages"] + dump["associatedMessages"]:
            for path, text in reader_errors(item):
                self.find("unreadable", "reader.value", f"{item['class']} " + re.sub(r"\d+", "#", path.split(".")[-1]) + ": " + re.sub(r"\d+", "#", text)[:60], item=subject(item["props"]), actual=text)
        for error in plain["errors"]:
            self.find("unreadable", "reader.folder." + error["stage"], "error", actual=error["message"])
        self.passed["reader"] += 1
        return True

    # --- Folders ----------------------------------------------------------------------------------

    def folders(self, wanted, several, plain, dump):
        """wanted: {path: number of items}. `several`: folders in which one item can become more than one."""
        found = Counter()
        for folder in plain["folders"]:
            found[tuple(folder["path"])] += folder["messageCount"]
        real = Counter(tuple(m["folder"]) for m in dump["messages"])
        for path, count in wanted.items():
            facts = {"id": "/".join(path), "features": []}
            if path not in found:
                self.same("folder.present", "present", "missing", facts, change="missing")
                continue
            self.passed["folder.present"] += 1
            self.same("folder.count", count, found[path], facts, change="fewer" if found[path] < count else "more")
            self.same("folder.rows", found[path], real[path], facts, change="rows-differ", kind="unreadable")
        for path in several:
            self.same("folder.present", True, path in found, {"id": "/".join(path)}, change="missing")
        for path in found:
            known = path in several or any(path == w[:len(path)] for w in wanted) or path in (("Deleted Items",), ("Calendar",), ("Calendars",), ("Tasks",), ("Contacts",), ("Junk Email",))
            if not known and found[path]:
                self.find("extra", "folder.extra", "not-in-source", item="/".join(path), actual=found[path])

    # --- Mail -------------------------------------------------------------------------------------

    def mails(self, written, messages, keep_deleted=True, originals_kept=None, junk_folder=None):
        found = {}
        for message in messages:
            if is_mail(message):
                found.setdefault(key_of(message["props"]), []).append(message)
        for mail in written:
            facts, state = mail["facts"], mail["state"]
            items = found.pop(facts["id"], [])
            wanted = 0 if state and state.get("deleted") and not keep_deleted else 1
            if len(items) != wanted:
                self.same("mail.present", wanted, len(items), facts, change="missing" if len(items) < wanted else "duplicated" if wanted else "deleted-kept",
                          kind="silent-loss" if len(items) < wanted else "extra")
                if not items or not wanted:
                    continue
            else:
                self.passed["mail.present"] += 1
                if not wanted:
                    continue
            message = items[0]
            folder = [junk_folder] if junk_folder and state and state.get("junk") else mail["folder"]
            self.same("mail.folder", folder, message["folder"], facts, change="other-folder")
            self.mail(facts, message)
            self.state(facts, state, mail["tags"], message["props"], junk_folder)
            if originals_kept is not None:
                kept = "0x6610" in message["props"]
                self.same("mail.original", originals_kept, kept, facts, change="absent" if originals_kept else "present", kind="privacy" if kept else "silent-loss")
                if kept and originals_kept:
                    self.same("mail.original-bytes", None, originals.problem(message, mail["raw"]), facts, change="differs")
        for key, items in found.items():
            self.find("extra", "mail.extra", "not-in-source", item=key or "", expected=0, actual=[subject(i["props"]) for i in items])

    def state(self, facts, state, tags, p, junk_folder=None):
        if state is None:
            self.not_run["mail.state"] += 1          # Nothing on the disk says it.
            return
        self.same("mail.read", bool(state.get("read")), bool(p.get("0x0E07", 0) & 1), facts)
        self.same("mail.star", bool(state.get("star")), p.get("0x1090") == 2, facts)
        verb = 102 if state.get("replied") else 104 if state.get("forwarded") else None
        self.same("mail.replied", verb, p.get("0x1081"), facts)
        self.same("mail.tags", sorted({t.translate(mailgen.CATEGORY) for t in tags}), sorted(p.get(KEYWORDS) or []), facts)

    def mail(self, f, message, prefix="mail"):
        p = message["props"]

        def same(name, expected, actual, change=None):
            return self.same(f"{prefix}.{name}", expected, actual, f, change)
        same("subject", spaces(f["subject"]), spaces(subject(p)))
        same("subject-column", spaces(f["subject"]), spaces(p.get("0x0E1D", subject(p)) if not re.match(r"\w{1,3}: ", f["subject"]) else f["subject"]))
        author = f["from"][0]
        same("from", [author[0] or author[1], author[1]], [p.get("0x0042"), p.get("0x0065")])
        same("sender", [f["sender"][0] or f["sender"][1], f["sender"][1]], [p.get("0x0C1A"), p.get("0x0C1F")])
        if len(f["from"]) > 1 and not self.codes["additional-from"]:
            self.find("silent-loss", f"{prefix}.from", "second-author-not-named", item=f["id"], features=f["features"], expected=f["from"], actual=dict(self.codes))
        for kind, name in ((1, "to"), (2, "cc"), (3, "bcc")):
            same(name, [[n or a, a] for n, a in f[name]], [[r["name"], r["address"]] for r in message["recipients"] if r["type"] == kind])
        entries = base64.b64decode((p.get("0x004F") or {}).get("base64", ""))
        # Outlook answers one author only. Several authors without a Reply-To are therefore the people to reply to.
        # Not in a draft: it would be sent with a Reply-To that nobody asked for.
        answer = f["replyto"] or (f["from"] if len(f["from"]) > 1 and not f["draft"] else [])
        same("replyto", True, all(text.encode("utf-16-le") in entries for one in answer for text in one if text), "missing")
        same("replyto-none", bool(answer), bool(entries), "made-up")
        for name, key in (("sent", "0x0039"), ("got", "0x0E06")):
            wanted, actual = f[name], p.get(key)
            if not (wanted is None and actual is None) and actual not in (wanted or []):
                self.same(f"{prefix}.{name}", wanted, actual, f, time_change(wanted, actual))
            else:
                self.passed[f"{prefix}.{name}"] += 1
        same("message-id", f["msgid"], p.get("0x1035"))
        same("in-reply-to", f["inreplyto"], p.get("0x1042"))
        same("references", " ".join(f["refs"]) or None, " ".join(p["0x1039"].split()) if p.get("0x1039") else None)
        same("importance", f["importance"], p.get("0x0017", 1))
        same("sensitivity", f["sensitivity"], p.get("0x0036", 0))
        same("receipt", f["receipt"], bool(p.get("0x0029")))
        same("draft", f["draft"], bool(p.get("0x0E07", 0) & 8))
        self.body(f, p, prefix, message["attachments"])
        self.files(f, message, prefix)

    def body(self, f, p, prefix, attachments):
        plain = p.get("0x1000")
        if f["plain"] is not None and not (f["html"] and f["texts"] > 1):
            self.same(f"{prefix}.text", lines(f["plain"]), lines(plain or ""), f)
        upper = {k.upper(): v for k, v in p.items()}
        source, error = compare._html_source(upper)
        if error:
            self.find("unreadable", f"{prefix}.html", "undecodable", item=f["id"], features=f["features"], actual=error)
            return
        if f["html"] and f["texts"] == 1:
            self.same(f"{prefix}.html", lines(f["html"][0]), lines(source) if source != compare.ABSENT else None, f)
        elif not f["html"]:
            self.same(f"{prefix}.html", compare.ABSENT, source, f, change="made-up")
        shown, error = compare._shown(upper, None)
        if error:
            self.find("unreadable", f"{prefix}.shown", "undecodable", item=f["id"], features=f["features"], actual=error)
            return
        wanted, actual = shown_lines(f, shown, [a["props"].get("0x3712") for a in attachments])
        self.same(f"{prefix}.shown", wanted, actual, f, change=sequence_change(wanted, actual))

    def files(self, f, message, prefix):
        found = message["attachments"]
        self.same(f"{prefix}.files", len(f["files"]), len(found), f, change="fewer" if len(found) < len(f["files"]) else "more")
        for want, have in zip(f["files"], found):
            if "mail" in want:
                if have["method"] != 5 or not isinstance(have.get("message"), dict):
                    self.same(f"{prefix}.attached", "a mail", f"method {have['method']}", f, change="not-a-mail")
                else:
                    self.mail({**want["mail"], "ref": f.get("ref")}, have["message"], "attached")
                continue
            p = have["props"]
            self.same(f"{prefix}.file.bytes", [want["size"], want["sha256"]], [have["size"], have["sha256"]], f, change="size" if want["size"] != have["size"] else "content")
            name = p.get("0x3707") or p.get("0x3704")
            if want["name"] is None:
                self.same(f"{prefix}.file.made-up-name", True, any("MadeUpName" in k for k in p), f, change="name-not-marked")
            else:
                self.same(f"{prefix}.file.name", want["name"], name, f)
            self.same(f"{prefix}.file.type", want["type"], p.get("0x370E"), f)
            shown = bool(want["cid"]) and f"[cid:{want['cid']}]" in f["shown"]
            made = p.get("0x3712") or ""
            if want["inline"] and not want["cid"] and MADE_ID.fullmatch(made):
                shown = True                # A picture between two texts is shown there, so it needs an ID.
            else:
                self.same(f"{prefix}.file.content-id", want["cid"], made or None, f)
            shown = shown and want["picture"]       # Outlook cannot draw other bytes, so such a file must stay in the list of files.
            self.same(f"{prefix}.file.hidden", shown, bool(p.get("0x3714", 0) & 4), f, change="hidden" if not shown else "not-inline")

    # --- Calendar ---------------------------------------------------------------------------------

    def shared(self, f, item, kind):
        p = item["props"]

        def same(name, expected, actual, change=None):
            return self.same(f"{kind}.{name}", expected, actual, f, change)
        same("text", lines(f["desc"] or ""), lines(p.get("0x1000") or ""))
        same("categories", sorted(c.translate(mailgen.CATEGORY) for c in f["cats"]), sorted(p.get(KEYWORDS) or []))
        same("importance", f["importance"], p.get("0x0017", 1))
        same("private", f["private"], p.get("0x0036", 0))
        same("created", f["created"], p.get("0x3007"), time_change([f["created"]], p.get("0x3007")))
        same("modified", f["modified"], p.get("0x3008"), time_change([f["modified"]], p.get("0x3008")))
        for name, value in f["own"].items():
            same("own", repr(value), repr(p.get(PUBLIC + name)))
        texts = everything(item)
        for value in f["anywhere"]:
            same("value", True, any(value in text for text in texts) or in_field(value, texts), change="not-found: " + value_kind(value))
        for value in with_nul(f):
            same("nul", True, in_field(value, texts), change="not-found")
        stored = {(a["props"].get("0x3707"), a["sha256"]) for a in item["attachments"]}
        for file in f["files"]:
            same("file", True, (file["name"], file["sha256"]) in stored, change="missing-or-changed")

    def events(self, written, messages):
        items = [m for m in messages if (m["class"] or "").startswith("IPM.Appointment")]
        for event in written:
            f = {**event["facts"], "ref": ("Calendars / " + event["calendar"], None)}
            mine = [m for m in items if token_of(m["props"]) == f["id"]]
            if not mine:
                self.same("event.present", "present", "missing", f, change="missing")
                continue
            self.passed["event.present"] += 1
            for m in mine:
                self.same("event.folder", ["Calendars", event["calendar"]], m["folder"], f, change="other-folder")
            dates = []
            for m in mine:
                try:
                    dates += self.dates_of(m, f)
                except (ValueError, KeyError, IndexError, OverflowError) as error:
                    self.not_run["event.dates"] += 1
                    self.find("oracle", "event.dates", "cannot-read-recurrence", item=f["id"], features=f["features"], actual=repr(error))
            limit = pimgen.ft(pimgen.HORIZON)
            wanted, actual = ([d for d in sorted(x) if int(d[0]) < int(limit)] for x in (f["dates"], dates))
            self.same("event.dates", wanted, actual, f, change=date_change(wanted, actual))
            first = min(mine, key=lambda m: int(m["props"].get(APPOINTMENT + "0x820D") or 0))
            self.shared(f, first, "event")
            p = first["props"]
            self.same("event.location", f["loc"], p.get(APPOINTMENT + "0x8208") or None, f)
            self.same("event.allday", f["allday"], bool(p.get(APPOINTMENT + "0x8215")), f)
            self.same("event.busy", 1 if f["tentative"] else f["busy"], p.get(APPOINTMENT + "0x8205"), f)
            self.zone(f, p)
            if f["alarms"] == 0 or f["reminder"] is not None or f["cancelled"]:
                self.same("event.reminder", f["reminder"], p.get(COMMON + "0x8501") if p.get(COMMON + "0x8503") else None, f)
            people = [[r["name"], r["address"]] for r in first["recipients"]]
            self.same("event.people", [], [x for x in f["people"] if x not in people], f, change="missing")

    def zone(self, f, p):
        """The clock time of the source must come out of the zone that is in the PST."""
        blob = p.get(APPOINTMENT + "0x825E")
        if f["allday"] or not blob:
            self.not_run["event.zone"] += 1
            return
        rules = recur.read_zone(base64.b64decode(blob["base64"]))
        wall = pimgen.clock(f["wall"])
        self.same("event.zone", f["dates"][0][0] if f["dates"] and f["dates"][0][0] == pimgen.ft(recur.to_utc(wall, f["zone"])) else pimgen.ft(recur.to_utc(wall, f["zone"])),
                  pimgen.ft(recur.zone_utc(rules, wall)), f, change="clock-differs")

    def dates_of(self, item, f):
        """[[start, end, title]] that Outlook shows for this item."""
        p, title = item["props"], subject(item["props"])
        blob = p.get(APPOINTMENT + "0x8216")
        if not p.get(APPOINTMENT + "0x8223") or not blob:
            return [[p.get(APPOINTMENT + "0x820D"), p.get(APPOINTMENT + "0x820E"), title]]
        pattern = recur.read_pattern(base64.b64decode(blob["base64"]))
        zone = p.get(APPOINTMENT + "0x8260") or p.get(APPOINTMENT + "0x825E")
        rules = recur.read_zone(base64.b64decode(zone["base64"])) if zone else [(0, 0, 0, 0, 0, (0,) * 8, (0,) * 8)]
        if pattern["last"] and pattern["end"] == 0x2022:
            self.same("event.occurrence-count", pattern["count"], recur.pattern_count(pattern), f, change="count-and-end-disagree")
        shown = recur.pattern_dates(pattern, pimgen.HORIZON)
        return [[pimgen.ft(recur.zone_utc(rules, a, True)), pimgen.ft(recur.zone_utc(rules, b, True)), name or title] for a, b, name in shown]

    def tasks(self, written, messages):
        items = [m for m in messages if (m["class"] or "").startswith("IPM.Task")]
        for task in written:
            f = {**task["facts"], "ref": ("Tasks / " + task["calendar"], None)}
            mine = [m for m in items if token_of(m["props"]) == f["id"]]
            if not mine:
                self.same("task.present", "present", "missing", f, change="missing")
                continue
            self.passed["task.present"] += 1
            if len(mine) > 1 and not f["series"]:
                self.same("task.present", 1, len(mine), f, change="duplicated", kind="extra")
            item = min(mine, key=lambda m: int(m["props"].get(TASK + "0x8105") or m["props"].get(TASK + "0x8104") or 0))
            p = item["props"]
            self.same("task.folder", ["Tasks", task["calendar"]], item["folder"], f, change="other-folder")
            self.same("task.title", f["title"], subject(p), f)
            self.shared(f, item, "task")
            if f["series"]:
                shown = sorted((d for m in mine for d in self.task_dates(m["props"]) if int(d[0] or d[1]) <= int(pimgen.ft(pimgen.HORIZON))), key=str)
                self.same("task.dates", f["dates"], shown, f, change="fewer" if len(shown) < len(f["dates"]) else "more" if len(shown) > len(f["dates"]) else "different")
                continue
            for name, key in (("start", "0x8104"), ("due", "0x8105"), ("finished", "0x810F")):    # days: the first two at midnight UTC, the third at midnight here
                self.same("task." + name, f[name], p.get(TASK + key), f, time_change([f[name]] if f[name] else None, p.get(TASK + key)))
            self.same("task.done", f["done"], bool(p.get(TASK + "0x811C")), f)
            self.same("task.percent", f["percent"], p.get(TASK + "0x8102") or 0, f)
            if f["status"] is not None:
                self.same("task.status", f["status"], p.get(TASK + "0x8101") or 0, f)
            if f["loc"]:
                self.same("task.value", True, any(f["loc"] in t for t in everything(item)), f, change="not-found: location")

    @staticmethod
    def task_dates(p):
        """[start, due, finished] of each date that Outlook shows of a task. It goes on from the days that the task has now."""
        start, due, done = p.get(TASK + "0x8104"), p.get(TASK + "0x8105"), bool(p.get(TASK + "0x811C"))
        blob = p.get(TASK + "0x8116")
        if done or not blob:
            return [[start, due, done]]
        pattern = recur.read_pattern(base64.b64decode(blob["base64"]))
        now = int(start or due)
        plain = {a for a, _, _ in recur.pattern_dates({**pattern, "from": 0, "to": 0}, pimgen.HORIZON)}
        # Outlook 16 has a moved date of a task on its new day, unless that day has a date of the pattern. With a time of
        # the day it never leaves that date, so nothing may write one: such a task shows a date that no source has.
        if any(m.time() != datetime.time() for m in pattern["modified"]):
            return [["a moved date with a time", None, False]]
        days = sorted({pimgen.ft(a) for a in plain | {m for m in pattern["modified"] if m.date() <= pimgen.HORIZON.date()}}, key=int)
        return [[start and type(start)(int(start) + int(d) - now), due and type(due)(int(due) + int(d) - now), False] for d in days if int(d) >= now]

    # --- Contacts ---------------------------------------------------------------------------------

    def contacts(self, written, groups, messages):
        cards = [m for m in messages if (m["class"] or "").startswith("IPM.Contact")]
        lists = [m for m in messages if (m["class"] or "").startswith("IPM.DistList")]
        self.same("contact.number", len(written), len(cards), {"id": "", "features": []}, change="fewer" if len(cards) < len(written) else "more")
        self.same("group.number", len(groups), len(lists), {"id": "", "features": []}, change="fewer" if len(lists) < len(groups) else "more")
        for card in written:
            f = {**card["facts"], "ref": ("Contacts / " + card["book"], None)}
            mine = [m for m in cards if any(re.search(rf"\b{f['id']}\b", t) for t in everything(m))]
            if not mine:
                self.same("contact.present", "present", "missing", f, change="missing")
                continue
            self.passed["contact.present"] += 1
            self.contact(f, mine[0], ["Contacts", card["book"]])
        for group in groups:
            facts = {"id": group["id"], "features": ["list"]}
            mine = [m for m in lists if m["props"].get("0x3001") == group["name"]]
            if not mine:
                self.same("group.present", "present", "missing", facts, change="missing")
                continue
            blobs = b"".join(base64.b64decode(b["base64"]) for b in mine[0]["props"].get(CONTACT + "0x8054") or [])
            for name, mail in group["members"]:
                if mail:
                    self.same("group.member", True, mail.encode("utf-16-le") in blobs, facts, change="missing")
                else:
                    self.same("group.member", True, bool(name) and name.encode("utf-16-le") in blobs, facts, change="nameless-missing")

    def contact(self, f, item, folder):
        p = item["props"]

        def same(name, expected, actual, change=None):
            return self.same("contact." + name, expected, actual, f, change)
        same("folder", folder, item["folder"], "other-folder")
        if f["fn"]:
            same("name", f["fn"], p.get("0x3001"))
        for name, key in (("given", "0x3A06"), ("surname", "0x3A11"), ("middle", "0x3A44"), ("prefix", "0x3A45"), ("suffix", "0x3A05"), ("nick", "0x3A4F"), ("title", "0x3A17")):
            same(name, f[name] or None, p.get(key) or None)
        for i, key in enumerate(("0x8083", "0x8093", "0x80A3")):
            same("email", f["mails"][i] if i < len(f["mails"]) else None, p.get(CONTACT + key))
        same("company", f["org"][0] if f["org"] else None, p.get("0x3A16"))
        same("note", lines(f["note"] or ""), lines(p.get("0x1000") or ""))
        same("categories", sorted(c.translate(mailgen.CATEGORY) for c in f["cats"]), sorted(p.get(KEYWORDS) or []))
        for name, key in (("birthday", "0x3A42"), ("anniversary", "0x3A41")):
            # Outlook stores midnight of this computer's zone, by the rules of that year or of today.
            wanted, actual = f[name], p.get(key)
            near = wanted and actual and (int(wanted) - int(actual)) / 36_000_000_000 in (0, *HOURS_EAST)
            same(name, wanted, wanted if near else actual, time_change([wanted] if wanted else None, actual))
        texts = everything(item)
        for value in f["anywhere"]:
            same("value", True, any(value in t for t in texts) or in_field(value, texts), "not-found: " + value_kind(value))
        for value in with_nul(f):
            same("nul", True, in_field(value, texts), "not-found")
        for kind, number in f["phones"]:
            key = {"work": "0x3A08", "home": "0x3A09", "cell": "0x3A1C"}.get(kind)
            if key and sum(k == kind for k, _ in f["phones"]) == 1:
                same("phone", number, p.get(key))
        if f["photo"]:
            same("photo", True, any(a["sha256"] == f["photo"] for a in item["attachments"]), "missing")

    # --- The report -------------------------------------------------------------------------------

    def alarms(self, case_reasons):
        """An issue that says something is lost or limited needs a reason in the case."""
        for code in self.losses:
            if code not in case_reasons:
                self.find("false-alarm", "report.issue", code, expected="no such issue", actual=self.codes[code])
            else:
                self.passed["report.issue"] += 1

    # --- The way back -----------------------------------------------------------------------------

    def returned(self, written, found, exact, junk_folder=None, keep_deleted=True):
        """The mails of an export. `found`: {folder path: [bytes as in the mbox]}"""
        for folder in {tuple(m["folder"]) for m in written}:
            mine = [m for m in written if tuple(m["folder"]) == folder and (keep_deleted or not (m["state"] or {}).get("deleted"))
                    and not (junk_folder and (m["state"] or {}).get("junk"))]
            back = found.get(folder)
            if back is None:
                self.same("export.folder", "present", "missing", {"id": "/".join(folder)}, change="missing")
                continue
            self.same("export.count", len(mine), len(back), {"id": "/".join(folder)}, change="fewer" if len(back) < len(mine) else "more")
            if len(mine) != len(back):
                continue
            for mail, raw in zip(mine, back):
                f = mail["facts"]
                if exact:
                    wanted = originals.without_state(mail["raw"])
                    wanted += b"" if wanted.endswith(b"\n") else b"\r\n"
                    self.same("export.bytes", wanted, originals.without_state(raw), f, change="differs")
                else:
                    self.rebuilt(f, raw, mail["raw"])
                self.returned_state(f, mail, raw)

    def returned_state(self, f, mail, raw):
        state = mail["state"]
        if state is None:
            return
        head = re.split(rb"\r?\n\r?\n", raw, maxsplit=1)[0]
        bits = re.search(rb"(?im)^X-Mozilla-Status: *([0-9a-f]{4})", head)
        bits = int(bits[1], 16) if bits else 0
        wanted = mailgen.status_bits({k: v for k, v in state.items() if k != "deleted"})
        self.same("export.state", wanted, bits & 0x1007, f, change=f"{wanted:04x}-{bits & 0x1007:04x}")
        keys = re.search(rb"(?im)^X-Mozilla-Keys: *(.*?)\s*$", head)
        names = sorted(compare.tag_name(k) for k in keys[1].decode().split()) if keys else []
        self.same("export.tags", sorted(set(mail["tags"])), sorted(self.tag_names.get(k, k) for k in names), f)

    tag_names = {}

    def rebuilt(self, f, raw, source):
        """A mail that the export made again, read with Python's own parser."""
        if originals.without_state(raw).rstrip() == originals.without_state(source).rstrip():
            return                      # It is the original. "mail.original" says so when it should not be there.
        mail = email.message_from_bytes(re.sub(rb"\r?\n", b"\r\n", raw), policy=email.policy.default)
        self.same("rebuilt.subject", spaces(f["subject"]), spaces(compare.decode_words(compare.Entity(raw).header("subject") or "")), f)
        self.same("rebuilt.message-id", f["msgid"], (mail["message-id"] or "").strip() or None, f)
        for name in ("to", "cc", "bcc"):
            self.same("rebuilt." + name, [a for _, a in f[name]], [a.addr_spec for a in mail[name].addresses] if mail[name] else [], f)
        self.same("rebuilt.replyto", [a for _, a in f["replyto"]], [a.addr_spec for a in mail["reply-to"].addresses] if mail["reply-to"] else [], f)
        if f["sent"]:
            when = mail["date"].datetime if mail["date"] else None
            if when and when.tzinfo is None:             # Python's way to say -0000
                when = when.replace(tzinfo=datetime.timezone.utc)
            actual = mailgen.filetime(when.timestamp()) if when else None
            kept = compare.Entity(raw).header("date") == compare.Entity(source).header("date")      # Python cannot read every form
            self.same("rebuilt.date", True, kept or actual in f["sent"], f, change=time_change(f["sent"], actual))
        hashes = []

        def walk(part, facts_list):
            for leaf in compare.Entity(part).leaves():
                if leaf.message:
                    hashes.append("mail")
                elif leaf.name or leaf.disposition == "attachment" or leaf.type not in ("text/plain", "text/html"):
                    hashes.append(mailgen.sha(leaf.decoded()[0]))
        walk(raw, f)
        self.same("rebuilt.files", Counter("mail" if "mail" in x else x["sha256"] for x in f["files"]), Counter(hashes), f, change="files-differ")

    def second_items(self, written, messages):
        """The fields that somebody made in Outlook must be in the PST that comes from the export too."""
        for thing in written:
            f = thing["facts"]
            mine = [m["props"] for m in messages if (m["class"] or "").startswith(("IPM.Appointment", "IPM.Task")) and token_of(m["props"]) == f["id"]]
            for name, value in f["own"].items():
                self.same("second.own", True, bool(mine) and all(repr(p.get(PUBLIC + name)) == repr(value) for p in mine), f, change="lost", kind="round-trip")

    def second_pst(self, first, second, exact):
        """Mail that went to Thunderbird and back must be as it was."""
        one = {}
        for m in first:
            if is_mail(m):
                one.setdefault((key_of(m["props"]), tuple(m["folder"])), []).append(m)
        for m in second:
            if not is_mail(m):
                continue
            key = (key_of(m["props"]), tuple(m["folder"]))
            if not one.get(key):
                self.find("round-trip", "second.mail", "not-in-first", item=key[0], actual=key[1])
                continue
            before = one[key].pop(0)
            for name in ("0x1000", "0x1013"):        # An mbox cannot say whether a text without a closing boundary ended in a line break.
                if lines(before["props"].get(name)) == lines(m["props"].get(name)) and name in m["props"]:
                    before["props"][name] = m["props"][name]
            changed = [d for d in originals.differences(before, m) if d != "folder" and (exact or not d.endswith(("0x007D", ":ContinuMailAuthors")))]
            if changed:
                self.find("round-trip", "second.value", ",".join(re.sub(r"file\d+", "file", c) for c in changed)[:120], item=key[0],
                          expected={c: before["props"].get(c) for c in changed}, actual={c: m["props"].get(c) for c in changed})
            else:
                self.passed["second.mail"] += 1
        for key, left in one.items():
            if left:
                self.find("round-trip", "second.mail", "missing", item=key[0], expected=key[1])


# --- Helpers --------------------------------------------------------------------------------------

def is_mail(m):
    kind = m["class"] or ""
    return not kind.startswith(("IPM.Appointment", "IPM.Task", "IPM.Contact", "IPM.DistList"))


def key_of(props):
    """The generator puts the number of the mail into the address of its author."""
    return (props.get("0x0065") or "").split("@")[0]


def token_of(props):
    return (re.match(r"(?:Canceled: )?(\S+)", subject(props)) or ["", ""])[1]


def subject(props):
    text = props.get("0x0037")
    return re.sub(r"\A\x01.", "", text, flags=re.S) if isinstance(text, str) else ""


def shown_lines(f, shown, ids):
    """What should be shown and what is. A picture without a Content-ID needs a made-up one to be shown between two texts. Not every
    such picture gets one, but one that has it must be the right file at the right place, and only once."""
    text = re.sub(rf"\[cid:({MADE_ID.pattern})\]", lambda m: f"\n[picture {ids.index(m[1])}]\n" if m[1] in ids else m[0], lines(shown))
    actual = [tidy(line) for line in text.split("\n") if tidy(line)]
    placed = [(f"[picture {line}]", True) if isinstance(line, int) else (tidy(line), False) for line in f.get("placed", f["shown"])]
    return [line for line, picture in placed if line and (not picture or line in actual)], actual


def lines(text):
    if isinstance(text, dict) and "base64" in text:
        return base64.b64decode(text["base64"]).replace(b"\r\n", b"\n").rstrip(b"\n")
    return re.sub(r"\r\n?", "\n", text).rstrip("\n") if isinstance(text, str) else text


def tidy(line):
    return re.sub(r"[ \t\n\r\f\xa0]+", " ", line).strip(" ")


def spaces(text):
    return re.sub(r"[ \t\r\n]+", " ", text or "").strip()


def everything(item):
    found = compare.searchable(item)
    for file in item["attachments"]:
        found += [v for v in file["props"].values() if isinstance(v, str)]
    return found


def with_nul(facts):
    """The texts of a contact, event or task with a NUL. Outlook shows a text up to there."""
    return [v for v in facts.values() if isinstance(v, str) and "\0" in v]


def in_field(value, texts):
    """CONVERSION-FIDELITY.md: such a text is in a field as it was, with \\0 for a NUL and two backslashes for one."""
    return "\0" in value and any(value.replace("\\", "\\\\").replace("\0", "\\0") in t for t in texts)


def value_kind(value):
    return ("urn" if value.startswith("urn:") else "link" if "://" in value else "address" if "@" in value else "number" if re.fullmatch(r"[+\d -]+", value) else "text")


def how(expected, actual):
    if actual in (None, "", [], False, "absent") and expected not in (None, "", [], False, "absent"):
        return "missing"
    if expected in (None, "", [], False, "absent"):
        return "made-up"
    return "different"


def time_change(expected, actual):
    if actual is None or not expected:
        return "missing" if expected else "made-up"
    seconds = (int(actual) - int(expected[0])) / 10_000_000
    size = abs(seconds)
    return ("later" if seconds > 0 else "earlier") + ("-seconds" if size < 60 else "-minutes" if size < 3600 else "-hours" if size <= 50400 else "-days")


def sequence_change(expected, actual):
    a, b = Counter(expected), Counter(actual)
    if a == b:
        return "order"
    return ("missing" if a - b else "") + ("+" if a - b and b - a else "") + ("added" if b - a else "")


def date_change(expected, actual):
    a, b = ({tuple(x) for x in side} for side in (expected, actual))
    if len(expected) != len(actual):
        return f"{'fewer' if len(actual) < len(expected) else 'more'}-dates"
    if {x[0] for x in a} != {x[0] for x in b}:
        return "start-differs"
    return "end-differs" if {x[:2] for x in a} != {x[:2] for x in b} else "title-differs"


def reader_errors(value, path=""):
    if isinstance(value, dict):
        if value.get("error"):
            yield path, str(value["error"])
        for key, item in value.items():
            if key != "notices":
                yield from reader_errors(item, f"{path}.{key}" if path else key)
    elif isinstance(value, list):
        for i, item in enumerate(value):
            yield from reader_errors(item, f"{path}[{i}]")
