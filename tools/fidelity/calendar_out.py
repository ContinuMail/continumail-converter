# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Compares exported calendar files with the PST and with what Thunderbird had before the import.

Nothing here comes from the converter: the PST is read by pst-validate, the calendar text, its rules and its time zones by
the code below, and the source is the database of Thunderbird. Four questions are asked:

  source   is every line of an event or a task as it was in Thunderbird?
  dates    has every series the dates that the PST has, on the clock and in UTC, and does every date say what it says there?
  values   is every value of the PST compared, of no meaning for the user, or in the file byte for byte?
  import   has a PST that is made of the calendar file the same dates, and all values that the file had kept?

    python tools/fidelity/calendar_out.py --cli <Mail2Pst.Cli> --validator <pst-validate> --exporter <calendar-export>
"""

import argparse
import base64
import bisect
import calendar
import collections
import datetime
import functools
import hashlib
import json
import re
import sqlite3
import struct
import subprocess
import sys
import tempfile
import urllib.parse
import zoneinfo
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent / "fuzz")]

import gen
import pim
import pim_cases
import recur
import tools
from pim import APPOINTMENT, COMMON, FIELD, MEETING, PUBLIC, TASK

DAY, MINUTE = datetime.timedelta(days=1), datetime.timedelta(minutes=1)
HORIZON = datetime.datetime(2034, 12, 31)


def horizon_of(start):
    """How far a series is looked at. The later parts of a divided one can begin after HORIZON."""
    return datetime.datetime(start.year + 4, 12, 31) if start > HORIZON else HORIZON


WEEKDAYS = ["MO", "TU", "WE", "TH", "FR", "SA", "SU"]
MARK = PUBLIC + "ContinuMailItem"


# --- The text (RFC 5545) --------------------------------------------------------------------------

class Part:
    def __init__(self, kind):
        self.kind, self.lines, self.parts = kind, [], []        # lines: (name, {parameter: value}, value)

    def all(self, name):
        return [line for line in self.lines if line[0] == name]

    def one(self, name):
        found = self.all(name)
        if len(found) > 1:
            raise ValueError(f"{name} is there {len(found)} times")
        return found[0] if found else None

    def value(self, name):
        found = self.one(name)
        return None if found is None else found[2]


def split_line(line):
    head, at, quoted = None, 0, False
    pieces = []
    for i, c in enumerate(line):
        if c == '"':
            quoted = not quoted
        elif not quoted and c in ":;":
            pieces.append(line[at:i])
            at = i + 1
            if c == ":":
                head = pieces
                break
    if head is None:
        raise ValueError("a line without a value: " + line[:40])
    parameters = {}
    for piece in head[1:]:
        name, _, value = piece.partition("=")
        if name.upper() in parameters:
            raise ValueError("a parameter twice")
        parameters[name.upper()] = re.sub(r"\^([n'^])", lambda m: {"n": "\n", "'": '"', "^": "^"}[m[1]], value.strip('"'))
    return head[0].upper(), parameters, line[at:]


def read_calendar(data):
    """The tree of a calendar file. Its form is checked on the way."""
    if data and not data.endswith(b"\r\n"):
        raise ValueError("no line end at the end")
    raw = data.split(b"\r\n")[:-1]
    if any(len(line) > 75 for line in raw):
        raise ValueError("a line is longer than 75 bytes")
    if any(b"\n" in line or b"\r" in line for line in raw):
        raise ValueError("a bare line end")
    for line in raw:
        line.decode("utf-8")                                    # no character is cut in two
    root = open_ = Part("")
    above = []
    for line in re.sub(b"\r\n[ \t]", b"", data).decode("utf-8").split("\r\n")[:-1]:
        if re.search("[\x00-\x08\x0b-\x1f\x7f]", line):
            raise ValueError("a control character")
        name, parameters, value = split_line(line)
        if name == "BEGIN":
            above.append(open_)
            part = Part(value.upper())
            open_.parts.append(part)
            open_ = part
        elif name == "END":
            if open_.kind != value.upper():
                raise ValueError("END of another part")
            open_ = above.pop()
        else:
            if open_.parts and open_.kind != "VCALENDAR":
                raise ValueError("a line after an inner part")
            open_.lines.append((name, parameters, value))
    if above:
        raise ValueError("a part without an end")
    return root


def plain(value):
    return re.sub(r"\\(.)", lambda m: "\n" if m[1] in "nN" else m[1], value, flags=re.S)


def items_of(value):
    return [plain(v) for v in re.split(r"(?<!\\)(?:\\\\)*,", value)] if "\\\\" not in value else [plain(v) for v in split_commas(value)]


def split_commas(value):
    out, now, i = [], "", 0
    while i < len(value):
        if value[i] == "\\":
            now += value[i:i + 2]
            i += 1
        elif value[i] == ",":
            out.append(now)
            now = ""
        else:
            now += value[i]
        i += 1
    return [*out, now]


def moment(text):
    return datetime.datetime.strptime(text.rstrip("Z"), "%Y%m%dT%H%M%S" if "T" in text else "%Y%m%d")


# --- Rules ----------------------------------------------------------------------------------------

def clock_text(t):
    return f"{t:%Y%m%dT%H%M%S}"


def micros(t):
    return round((t - recur.EPOCH).total_seconds() * 1_000_000)


def rule_of(text):
    rule = {}
    for piece in text.split(";"):
        name, _, value = piece.partition("=")
        if name in rule:
            raise ValueError("a part of a rule twice")
        rule[name] = value
    if unknown := set(rule) - {"FREQ", "INTERVAL", "COUNT", "UNTIL", "BYDAY", "BYMONTHDAY", "BYMONTH", "BYSETPOS", "BYYEARDAY", "WKST"}:
        raise ValueError(f"unknown in a rule: {unknown}")
    return rule


@functools.lru_cache(100)
def changes_of(rule, begin, off):
    """When a rule of a time zone changes the clock."""
    first = begin
    if begin.year == 1601:                                      # as Outlook writes it: from always on
        first = begin.replace(year=1998)
        first = next(first + i * DAY for i in range(366) if expand(rule, first + i * DAY, first + i * DAY, lambda t: t))
    return expand(rule, first, datetime.datetime(2200, 1, 1), lambda t: t - off * MINUTE)


def expand(text, start, until, to_utc):
    """Clock times of a rule (RFC 5545, 3.3.10), period by period. The start must be one of them, as RFC 5545 asks."""
    rule = rule_of(text)
    freq, every = rule["FREQ"], int(rule.get("INTERVAL", 1))
    count = int(rule["COUNT"]) if "COUNT" in rule else None
    numbers = lambda name: [int(n) for n in rule[name].split(",")] if name in rule else None
    byday = [(int(m[1] or 0), WEEKDAYS.index(m[2])) for m in (re.fullmatch(r"([+-]?\d+)?([A-Z]{2})", d) for d in rule["BYDAY"].split(","))] if "BYDAY" in rule else None
    monthdays, months, setpos, yeardays = map(numbers, ("BYMONTHDAY", "BYMONTH", "BYSETPOS", "BYYEARDAY"))
    first = start.date()
    week_start = WEEKDAYS.index(rule.get("WKST", "MO"))

    def periods():
        n = 0
        while True:
            if freq == "DAILY":
                begin = first + n * every * DAY
                yield [begin]
            elif freq == "WEEKLY":
                begin = first - (first.weekday() - week_start) % 7 * DAY + n * every * 7 * DAY
                yield [begin + i * DAY for i in range(7)]
            elif freq == "MONTHLY":
                year, month = divmod(first.year * 12 + first.month - 1 + n * every, 12)
                yield [datetime.date(year, month + 1, d) for d in range(1, calendar.monthrange(year, month + 1)[1] + 1)]
            elif freq == "YEARLY":
                year = first.year + n * every
                yield [datetime.date(year, 1, 1) + i * DAY for i in range(366 if calendar.isleap(year) else 365)]
            else:
                raise ValueError("FREQ=" + freq)
            n += 1

    def fits(day):
        length = calendar.monthrange(day.year, day.month)[1]
        if months and day.month not in months:
            return False
        if monthdays and day.day not in [m if m > 0 else length + 1 + m for m in monthdays]:
            return False
        if yeardays:
            days = 366 if calendar.isleap(day.year) else 365
            if day.timetuple().tm_yday not in [d if d > 0 else days + 1 + d for d in yeardays]:
                return False
        if byday:
            in_year = freq == "YEARLY" and not months
            at, size = (day.timetuple().tm_yday, 366 if calendar.isleap(day.year) else 365) if in_year else (day.day, length)
            if not any(w == day.weekday() and n in (0, (at - 1) // 7 + 1, -((size - at) // 7 + 1)) for n, w in byday):
                return False
        elif freq == "WEEKLY" and day.weekday() != first.weekday():
            return False
        elif freq in ("MONTHLY", "YEARLY") and not monthdays and not yeardays and day.day != first.day:
            return False
        if freq == "YEARLY" and not months and not yeardays and not byday and day.month != first.month:
            return False
        return True

    end = moment(rule["UNTIL"]) if "UNTIL" in rule else None
    found, empty = [], 0
    for days in periods():
        if days[0] > until.date() or empty > 2000:
            break
        some = [d for d in days if fits(d)]
        if setpos:
            some = [some[p - 1 if p > 0 else p] for p in setpos if abs(p) <= len(some)]
        empty = 0 if some else empty + 1
        for day in sorted(set(some)):
            if day < first:
                continue
            at = datetime.datetime.combine(day, start.time())
            if end is not None and ((to_utc(at) if rule["UNTIL"].endswith("Z") else at if "T" in rule["UNTIL"] else at.replace(hour=0, minute=0, second=0)) > end) or count is not None and len(found) == count:
                return found
            if at.date() > until.date():
                return found
            found.append(at)
    return found


# --- Time zones -----------------------------------------------------------------------------------

def offset_minutes(text):
    return (1 if text[0] == "+" else -1) * (int(text[1:3]) * 60 + int(text[3:5]))


class Zone:
    """What a VTIMEZONE says. A name that is known must have the same clock in the zone data of this computer."""

    def __init__(self, part):
        self.name = plain(part.value("TZID"))
        self.changes = []
        for p in part.parts:
            begin, off, on = moment(p.value("DTSTART")), offset_minutes(p.value("TZOFFSETFROM")), offset_minutes(p.value("TZOFFSETTO"))
            rule = p.value("RRULE")
            starts = changes_of(rule, begin, off) if rule else [begin]      # on the clock before the change
            self.changes += [(s - off * MINUTE, on, off) for s in starts]
        self.changes.sort()
        self.offsets = {c[1] for c in self.changes} | {c[2] for c in self.changes}
        try:
            self.known = zoneinfo.ZoneInfo(self.name)
        except (zoneinfo.ZoneInfoNotFoundError, ValueError):
            self.known = None

    def offset(self, utc):
        at = bisect.bisect_right(self.changes, utc, key=lambda c: c[0])
        return self.changes[at - 1][1] if at else self.changes[0][2]

    def utc(self, local):
        """The moment that Thunderbird takes: the second of two equal hours, and an hour early for one that is skipped (162.0 and ESR 153.9.0).
        RFC 5545 (3.3.5) and Outlook mean the first of two, and the hour after a skipped one."""
        fits = sorted(local - o * MINUTE for o in self.offsets if self.offset(local - o * MINUTE) == o)
        found = fits[-1] if fits else local - self.offset(local + DAY) * MINUTE
        if self.known:
            theirs = local.replace(tzinfo=self.known, fold=1).astimezone(datetime.timezone.utc).replace(tzinfo=None)
            if theirs != found:
                raise ValueError(f"the rules of {self.name} in the file give {found}, those of this computer {theirs}")
        return found


class Here:
    """The zone of this computer."""
    offset = staticmethod(lambda utc: round((utc.replace(tzinfo=datetime.timezone.utc).astimezone().replace(tzinfo=None) - utc) / MINUTE))
    utc = staticmethod(lambda local: local.replace(fold=1).astimezone(datetime.timezone.utc).replace(tzinfo=None))


def clock_of(zone, utc):
    return utc + zone.offset(utc) * MINUTE


def shows(zone, utc):
    """Whether Thunderbird turns this moment into the right clock time. It looks up the offset of the digits of UTC as if they were a local
    time, for each time that it stored with a zone and for each that it shows in another one (reload.py, 162.0 and ESR 153.9.0)."""
    return utc + (utc - zone.utc(utc)) == clock_of(zone, utc)


# --- Occurrences of a calendar file ---------------------------------------------------------------

ONCE = ("DTSTART", "DTEND", "DUE", "RECURRENCE-ID", "RRULE", "CREATED", "LAST-MODIFIED", "SUMMARY", "DESCRIPTION", "LOCATION", "STATUS", "TRANSP", "CLASS", "PRIORITY", "SEQUENCE", "ORGANIZER", "URL",
        "COMPLETED", "PERCENT-COMPLETE", "X-MOZ-LASTACK", "X-MOZ-SNOOZE-TIME")


class File:
    def __init__(self, data):
        root = read_calendar(data)
        if [p.kind for p in root.parts] != ["VCALENDAR"] or root.lines:
            raise ValueError("not one calendar")
        self.calendar = root.parts[0]
        for name, value in (("VERSION", "2.0"),):
            if self.calendar.value(name) != value:
                raise ValueError(name)
        self.zones = {}
        for p in self.calendar.parts:
            if p.kind == "VTIMEZONE":
                zone = Zone(p)
                if zone.name in self.zones:
                    raise ValueError("a time zone twice")
                self.zones[zone.name] = zone
        self.items = [p for p in self.calendar.parts if p.kind != "VTIMEZONE"]
        for p in self.items:
            if p.kind not in ("VEVENT", "VTODO"):
                raise ValueError("unknown part " + p.kind)
            for name in ("UID", "DTSTAMP"):
                if not p.value(name):
                    raise ValueError(f"{p.kind} without {name}")
            for name in ONCE:
                p.one(name)
            for a in p.parts:
                if a.kind != "VALARM" or not a.value("ACTION") or not a.value("TRIGGER") or a.value("ACTION") == "DISPLAY" and a.value("DESCRIPTION") is None:
                    raise ValueError("a reminder that is not whole")
        self.groups = collections.defaultdict(list)
        for p in self.items:
            self.groups[plain(p.value("UID"))].append(p)
        self.unsafe = []                                        # lines that Thunderbird shows an hour wrong, at once or after a restart
        for p in self.items:
            self.look(p)
        self.put_back()

    # The hidden line of the export: S and E are the times, A a reminder, R a rule, D the name of a date, U the series of a date that is an item
    # of its own, N a date that only the file needs.
    def marks(self, p):
        found = p.value("X-CONTINUMAIL-TIME")
        return [(part[0], [urllib.parse.unquote(v) for v in part[2:].split("/")]) for part in found.split("|")] if found else []

    def zone_named(self, said):
        if said == "UTC":
            return None
        name = plain(re.search("^TZID:(.*?)\r?$", said, re.M)[1]) if said.startswith("BEGIN:") else said
        return self.zones[name]

    def look(self, p):
        marks, repeats = self.marks(p), bool(p.all("RRULE"))
        said = {k: v for k, v in marks if k in "SE"}
        for name, key in (("DTSTART", "S"), ("DTEND", "E"), ("DUE", "E"), ("RECURRENCE-ID", None)):
            line = p.one(name)
            if line is None or "T" not in line[2]:
                continue
            at, to_utc, _ = self.time(line)
            if key in said and (moment(said[key][0]) != (to_utc(at) if "TZID" in line[1] else at) or said[key][0].endswith("Z") != (line[2].endswith("Z") or "TZID" in line[1])):
                raise ValueError(f"the hidden line speaks of another {name}")
            zone = self.zones.get(line[1].get("TZID"))
            if zone:
                utc = to_utc(at)
                first = utc - 60 * MINUTE
                right = shows(zone, utc) and clock_of(zone, utc) == at and clock_of(zone, first) != at
                right = right and (repeats or name == "RECURRENCE-ID" or shows(Here, utc))
                # The first of two equal hours, where Thunderbird has the second one and the same clock.
                if key in said and (exact := moment(said[key][1])) != utc:
                    right = not repeats and exact == first and clock_of(zone, exact) == at and shows(zone, utc) and shows(Here, utc) and clock_of(Here, utc) == clock_of(Here, exact)
            elif line[2].endswith("Z"):
                right = repeats or name == "RECURRENCE-ID" or shows(Here, at)
            else:
                right = key not in said or repeats or clock_of(Here, moment(said[key][1][:-1])) == at
            if not right:
                self.unsafe.append(f"{name}{line[1]}:{line[2]}")

    def put_back(self):
        for p in [p for p in self.items if any(k == "U" for k, _ in self.marks(p))]:
            marks = dict(self.marks(p))
            uid, day = marks["U"][0], marks["D"][0]
            series = next(q for q in self.groups[uid] if not q.all("RECURRENCE-ID"))
            gone = [line for line in series.lines if line[0] == "EXDATE" and line[2] == day]
            if len(gone) != 1:
                raise ValueError("a date of its own that the series still has")
            series.lines.remove(gone[0])
            zone = self.zones[gone[0][1]["TZID"]]
            p.lines = [("UID", {}, series.value("UID")) if line[0] == "UID" else line for line in p.lines if line[0] != "X-MOZ-SNOOZE-TIME"] + [("RECURRENCE-ID", gone[0][1], day)]
            series.lines += [(f"X-MOZ-SNOOZE-TIME-{micros(zone.utc(moment(day)))}", {}, line[2]) for line in p.all("X-MOZ-SNOOZE-TIME")]
            del self.groups[plain(p.value("UID")) + "-" + day]
            self.groups[uid].append(p)
        for parts in self.groups.values():
            master = next((q for q in parts if not q.all("RECURRENCE-ID")), None)
            marks = self.marks(master) if master else []
            first = next((v for k in "SE" for m, v in marks if m == k), None)
            loose = first is not None and not first[0].endswith("Z") and bool(master.all("RRULE") or master.all("RDATE"))
            zone = self.zone_named(first[2]) if first else None
            if loose:
                rules = {v[0]: v[1] for k, v in marks if k == "R"}
                for i, line in enumerate(master.lines):
                    name, parameters, value = line
                    if name in ("RRULE", "RDATE", "EXDATE"):
                        text = name + "".join(f";{k}={v}" for k, v in parameters.items()) + ":" + value
                        if text in rules:
                            master.lines[i] = split_line(rules[text])
                        elif name != "RRULE" and "T" in value and not parameters:
                            master.lines[i] = (name, {"TZID": zone.name}, value)
                    elif re.fullmatch(r"X-MOZ-SNOOZE-TIME-\d+", name):
                        master.lines[i] = (f"X-MOZ-SNOOZE-TIME-{micros(zone.utc(recur.EPOCH + datetime.timedelta(microseconds=int(name[18:]))))}", parameters, value)
            elif any(k == "R" for k, _ in marks):
                rules = {v[0]: v[1] for k, v in marks if k == "R"}
                master.lines = [split_line(rules.get(f"RRULE:{line[2]}", f"RRULE:{line[2]}")) if line[0] == "RRULE" else line for line in master.lines]
            for p in list(parts):
                its = self.marks(p)
                for key, value in its:
                    if key in "SE":
                        name = "DTSTART" if key == "S" else "DUE" if p.kind == "VTODO" else "DTEND"
                        exact, own = moment(value[1][:-1]), self.zone_named(value[2])
                        clock = own and clock_of(own, exact)
                        # Of two equal hours a line can only say the second. A series has the clock.
                        tied = own and (p.all("RRULE") or own.utc(clock) == exact)
                        p.lines = [(name, {"TZID": own.name}, clock_text(clock)) if tied and line[0] == name else (name, {}, value[1]) if line[0] == name else line for line in p.lines]
                    elif key == "D":
                        at = p.one("RECURRENCE-ID")
                        own = zone or self.zones.get((master.one("DTSTART") or master.one("DUE"))[1].get("TZID")) if master else self.zone_named(dict(its)["Z"][0])
                        if self.time(at)[1](moment(at[2].rstrip("Z"))) != own.utc(moment(value[0])):
                            raise ValueError("another name of a date")
                        p.lines[p.lines.index(at)] = ("RECURRENCE-ID", {"TZID": own.name}, value[0])
                if loose and p is not master and (at := p.one("RECURRENCE-ID")) and not at[1] and at[2][-1] != "Z":
                    p.lines[p.lines.index(at)] = ("RECURRENCE-ID", {"TZID": zone.name}, at[2])
                for key, value in its:
                    if key == "A":
                        self.reminder(p, value)
                p.lines = [line for line in p.lines if line[0] != "X-CONTINUMAIL-TIME"]
                if any(k == "N" for k, _ in its):
                    day, start = p.one("RECURRENCE-ID"), p.one("DTSTART") or p.one("DUE")
                    if (day[1], day[2]) != (start[1], start[2]) or p.value("SUMMARY") != master.value("SUMMARY"):
                        raise ValueError("a date that is not as its series")
                    parts.remove(p)
                    self.items.remove(p)

    def reminder(self, p, value):
        """The moment must be the one that the old line meant."""
        fire, line = moment(value[0][:-1]), split_line(value[1])
        alarm = next(a for a in p.parts if a.value("TRIGGER") == value[0])
        of = (p.one("DUE") or p.one("DTEND")) if line[1].get("RELATED") == "END" else p.one("DTSTART")
        at, to_utc, _ = self.time(of)
        early = before(line, datetime.timedelta())
        if fire not in (to_utc(at - early), to_utc(at) - early):
            raise ValueError(f"a reminder at {fire}, and {at} less {early}")
        alarm.lines = [line if old[0] == "TRIGGER" else old for old in alarm.lines]

    def time(self, line):
        """(clock, function to UTC, is it a day)"""
        name, parameters, value = line
        if parameters.get("VALUE") == "DATE":
            if len(value) != 8:
                raise ValueError(name + " is no day")
            return moment(value), None, True
        if "T" not in value:
            raise ValueError(name + " has no time")
        if value.endswith("Z"):
            return moment(value), lambda t: t, False
        if "TZID" in parameters:
            return moment(value), self.zones[parameters["TZID"]].utc, False      # a zone that is not in the file is an error
        return moment(value), lambda t: recur.to_utc(t, "floating"), False

    def dates(self, uid):
        """Every date of an item up to the horizon: {(UTC, day?): the part that describes it, start, end}"""
        parts = self.groups[uid]
        masters = [p for p in parts if not p.all("RECURRENCE-ID")]
        if len(masters) > 1:
            raise ValueError("two items with one ID")
        out = []
        changed = {}
        for p in parts:
            if line := p.one("RECURRENCE-ID"):
                at, to_utc, is_day = self.time(line)
                key = at if is_day else to_utc(at)
                if key in changed:
                    raise ValueError("a date is changed twice")
                changed[key] = p
        used = set()
        for p in masters:
            ends = "DUE" if p.kind == "VTODO" else "DTEND"
            line = p.one("DTSTART") or p.one("DUE")
            if line is None:
                out.append((None, None, False, p))
                continue
            start, to_utc, is_day = self.time(line)
            starts, horizon = [start], horizon_of(start)
            for _, _, text in p.all("RRULE"):
                dates = expand(text, start, horizon, to_utc or (lambda t: t))
                if not dates or dates[0] != start:
                    raise ValueError("the first date is none of its rule: " + text)
                starts += dates
            for name, parameters, value in p.all("RDATE"):
                more = [self.time((name, parameters, v))[0] for v in value.split(",")]
                starts += [d for d in more if d <= horizon or not p.all("RRULE")]        # the rule stops there too
            keys = {(s if is_day else to_utc(s)): s for s in starts}
            for name, parameters, value in p.all("EXDATE"):
                for v in value.split(","):
                    at, own, own_day = self.time((name, parameters, v))
                    if own_day != is_day:
                        raise ValueError("EXDATE of another kind")
                    if keys.pop(at if is_day else own(at), None) is None and at <= horizon:
                        raise ValueError(f"EXDATE {v} is no date of the series")
            last = p.one(ends)
            finish, end_utc, end_day = self.time(last) if last else (start + DAY if is_day else start, to_utc, is_day)
            if end_day != is_day:
                raise ValueError("a day and a time in one item")
            for key, s in keys.items():
                if key in changed:
                    used.add(key)
                    continue
                if is_day:
                    out.append((s, s + (finish - start), True, p))
                elif last and line[1:2] == last[1:2] and line[2].endswith("Z") == last[2].endswith("Z"):
                    # Thunderbird and Outlook keep the time on the clock. In a series Thunderbird counts the time that passes in the first date.
                    passes = end_utc(finish) - to_utc(start) if len(keys) > 1 and "TZID" in line[1] else finish - start
                    out.append((key, end_utc(s + passes), False, p))
                else:
                    out.append((key, key + (end_utc(finish) - to_utc(start)), False, p))
        if masters and masters[0].all("RRULE") and {k for k in changed if k <= horizon} - used:
            raise ValueError("a changed date is no date of the series")
        for key, p in changed.items():
            if masters and masters[0].all("RRULE") and key > horizon:
                continue        # as pst_dates does; the rule itself is compared up to that day too
            line, last = p.one("DTSTART") or p.one("DUE"), p.one("DUE" if p.kind == "VTODO" else "DTEND")
            start, to_utc, is_day = self.time(line)
            finish, end_utc, _ = self.time(last) if last else (start + DAY if is_day else start, to_utc, is_day)
            out.append((start, finish, True, p) if is_day else (to_utc(start), end_utc(finish), False, p))
        return sorted(out, key=lambda d: (d[0] or datetime.datetime.min, d[2]))


# --- The source: what Thunderbird had -------------------------------------------------------------

def rows(db, table, order="rowid"):
    db.row_factory = sqlite3.Row
    return [dict(r) for r in db.execute(f"SELECT * FROM {table} ORDER BY {order}")]


def source_items(path):
    """{(ID, date): [lines]} in one form, from the database."""
    db = sqlite3.connect(path)
    side = {t: collections.defaultdict(list) for t in ("properties", "parameters", "attendees", "alarms", "attachments", "relations")}
    for table, found in side.items():
        for r in rows(db, "cal_" + table):
            found[r["item_id"], r["recurrence_id"]].append(r)
    rules = collections.defaultdict(list)
    for r in rows(db, "cal_recurrence"):
        rules[r["item_id"]].append(r["icalString"])
    out = {}

    def when(name, micros, zone, day):
        utc = recur.EPOCH + datetime.timedelta(microseconds=micros)
        if day:
            return name, {"VALUE": "DATE"}, f"{utc:%Y%m%d}"
        if zone == "floating":
            return name, {}, f"{utc:%Y%m%dT%H%M%S}"
        if zone == "UTC":
            return name, {}, f"{utc:%Y%m%dT%H%M%SZ}"
        local = utc.replace(tzinfo=datetime.timezone.utc).astimezone(zoneinfo.ZoneInfo(zone))
        return name, {"TZID": zone}, f"{local:%Y%m%dT%H%M%S}"

    for table in ("events", "todos"):
        whole = {r["id"] for r in rows(db, "cal_" + table) if r["recurrence_id"] is None and (r["flags"] or 0) & 8}
        for r in rows(db, "cal_" + table):
            key, day = (r["id"], r["recurrence_id"]), bool((r["flags"] or 0) & 8)
            lines = []
            times = (("DTSTART", "event_start"), ("DTEND", "event_end")) if table == "events" else (("DTSTART", "todo_entry"), ("DUE", "todo_due"), ("COMPLETED", "todo_completed"))
            for name, column in times:
                if r[column] is not None:
                    lines.append(when(name, r[column], r[column + "_tz"] or "floating", day and name != "COMPLETED"))
            if r["recurrence_id"] is not None:
                lines.append(when("RECURRENCE-ID", r["recurrence_id"], r["recurrence_id_tz"], r["id"] in whole))
            if r["alarm_last_ack"]:
                lines.append(when("X-MOZ-LASTACK", r["alarm_last_ack"], "UTC", False))
            for name, column in (("CREATED", "time_created"), ("LAST-MODIFIED", "last_modified")):
                if r[column] is not None:
                    lines.append(when(name, r[column], "UTC", False))
            for name, column in (("SUMMARY", "title"), ("PRIORITY", "priority"), ("CLASS", "privacy"), ("STATUS", "ical_status")):
                if r[column] is not None:
                    lines.append((name, {}, str(r[column])))
            parameters = collections.defaultdict(dict)
            for p in side["parameters"][key]:
                value = p["value"]
                parameters[p["key1"].upper()][p["key2"].upper()] = value.decode() if isinstance(value, bytes) else value
            for p in side["properties"][key]:
                value = p["value"].decode() if isinstance(p["value"], bytes) else p["value"]
                lines.append((p["key"], parameters[p["key"]], value))
            for t in ("attendees", "attachments", "relations"):
                for p in side[t][key]:
                    lines.append(split_line(re.sub("\r?\n[ \t]", "", p["icalString"]).strip()))
            if r["recurrence_id"] is None:
                lines += [split_line(text.strip()) for text in rules[r["id"]]]
            alarms = [sorted(map(form, read_alarm(p["icalString"]))) for p in side["alarms"][key]]
            out[key] = (sorted(map(form, lines)), sorted(alarms))
    db.close()
    return out


def read_alarm(text):
    lines = re.sub("\r?\n[ \t]", "", text).replace("\r\n", "\n").strip().split("\n")
    return [split_line(line) for line in lines[1:-1]]


TEXTS = {"SUMMARY", "DESCRIPTION", "LOCATION", "COMMENT", "CONTACT"}


def form(line, exported=False):
    name, parameters, value = line
    parameters = dict(parameters)
    if name in TEXTS and exported:
        value = plain(value)
    if name == "ATTENDEE" or name == "ORGANIZER":
        value = value[:7].lower() + value[7:]
    if name == "ATTACH" and parameters.get("ENCODING") == "BASE64":
        value = hashlib.sha256(base64.b64decode(value)).hexdigest()
    if name == "RRULE":
        value = ";".join(sorted(value.split(";")))
    if name == "DESCRIPTION" and parameters.get("ALTREP", "").startswith("data:"):
        parameters["ALTREP"] = urllib.parse.unquote(parameters["ALTREP"])
    if name == "ATTENDEE":                                      # what RFC 5545 says when nothing is said
        parameters = {k: v for k, v in parameters.items() if (k, v) not in (("ROLE", "REQ-PARTICIPANT"), ("PARTSTAT", "NEEDS-ACTION"), ("CUTYPE", "INDIVIDUAL"), ("RSVP", "FALSE"))}
    return name, tuple(sorted(parameters.items())), value


def judge_source(source, file):
    """[(ID, date), what] for every line that is not as it was."""
    wrong, seen = [], {}
    for p in file.items:
        line = p.one("RECURRENCE-ID")
        date = None
        if line:
            at, to_utc, is_day = file.time(line)
            date = round(((at if is_day or not line[1].get("TZID") else to_utc(at)) - recur.EPOCH).total_seconds() * 1_000_000)
        key = (plain(p.value("UID")), date)
        if key in seen:
            wrong.append((str(key), "is there twice"))
        seen[key] = p
    for key in sorted(source.keys() | seen.keys(), key=str):
        if key not in seen or key not in source:
            wrong.append((str(key), "is missing" if key in source else "was not in Thunderbird"))
            continue
        lines, alarms = source[key]
        lines = [line for line in lines if line[0] != "X-CONTINUMAIL-VALUE"]                 # compared with the PST
        found = [form(line, True) for line in seen[key].lines if line[0] not in ("UID", "DTSTAMP", "X-CONTINUMAIL-VALUE")]
        # An event takes up time when nothing else is said (RFC 5545, 3.8.2.7).
        if not any(line[0] == "TRANSP" for line in lines):
            found = [line for line in found if line != ("TRANSP", (), "OPAQUE")]
        a, b = collections.Counter(lines), collections.Counter(found)
        start = next((line for line in lines if line[0] == "DTSTART"), None)
        if start and dict(start[1]).get("VALUE") == "DATE" and not any(line[0] == "DTEND" for line in lines):       # one day (3.6.1)
            b.subtract([("DTEND", start[1], f"{moment(start[2]) + DAY:%Y%m%d}")] if file.groups[key[0]][0].kind == "VEVENT" else [])
        wrong += [(str(key), f"missing: {str(line)[:200]}") for line in (a - b).elements()] + [(str(key), f"added: {str(line)[:200]}") for line in (b - a).elements()]
        if any(p.kind != "VALARM" for p in seen[key].parts):
            wrong.append((str(key), "an unknown part"))
        # The same reminder twice is one reminder.
        if {tuple(a) for a in alarms} != {tuple(sorted(form(line) for line in p.lines)) for p in seen[key].parts}:
            wrong.append((str(key), f"reminders: {alarms} became {[p.lines for p in seen[key].parts]}"))
    return wrong


# --- The PST --------------------------------------------------------------------------------------

def utc_of(value):
    return None if value is None else recur.EPOCH + datetime.timedelta(microseconds=int(value) // 10 - 11644473600 * 10**6)


def text_of(value):
    return pim.subject(value) if isinstance(value, str) else None


def blob(value):
    if value is None:
        return None
    if "base64" not in value:
        raise ValueError("too large for this check")
    return base64.b64decode(value["base64"])


# The zones among the cases whose rules were others before (CLDR, windowsZones.xml).
SYSTEM = {"Eastern Standard Time": "America/New_York", "Russian Standard Time": "Europe/Moscow"}


def name_of(data):
    """The name in a definition of a time zone (MS-OXOCAL 2.2.1.41)."""
    return data[8:8 + 2 * struct.unpack_from("<H", data, 6)[0]].decode("utf-16-le")


def pst_dates(m):
    """[(start, end, day?, {what it says})] of one item, from its values alone. UTC, or days."""
    p = m["props"]
    if m["class"].startswith("IPM.Task"):
        return task_dates(p)
    start, end, days = utc_of(p[APPOINTMENT(0x820D)]), utc_of(p[APPOINTMENT(0x820E)]), p.get(APPOINTMENT(0x8215), False)
    says = {"title": text_of(p.get("0x0037")) or "", "place": p.get(APPOINTMENT(0x8208)) or "", "busy": p.get(APPOINTMENT(0x8205), 2), "off": bool(p.get(APPOINTMENT(0x8217), 0) & 4),
            "class": p.get("0x0036", 0), "importance": p.get("0x0017", 1), "text": p.get("0x1000") or "", "reminder": p.get(APPOINTMENT(0) and COMMON(0x8501)) if p.get(COMMON(0x8503)) else None}
    pattern = blob(p.get(APPOINTMENT(0x8216)))
    zone = blob(p.get(APPOINTMENT(0x8260)) or p.get(APPOINTMENT(0x825E)))
    if pattern is None:
        if days:
            local = lambda t: day_near(t, zone)
            return [(local(start), local(end) if end != start else local(start) + DAY, True, says)]
        return [(start, end, False, says)]
    seen = pim.read_appointment(pattern)
    rules = recur.read_zone(zone)
    exact = {n: p.get(FIELD + n) for n in ("Exact start", "Exact end")}
    seconds = [datetime.timedelta(seconds=int(exact[n][-2:])) if exact[n] else datetime.timedelta() for n in ("Exact start", "Exact end")]
    def to_utc(t, own=None):
        # Outlook has the rules of each year for a zone that Windows knows, as long as the stored rule is one of them.
        name = SYSTEM.get(name_of(zone))
        first = datetime.datetime(seen["start"].year, seen["start"].month, seen["start"].day) + seen["from"] * MINUTE if name else None
        if name and recur.zone_utc(rules, first, series=True) == recur.to_utc(first, name, fold=0):
            theirs = [recur.to_utc(t, name, fold=n) for n in (0, 1)]
        else:
            off = lambda c: recur.zone_utc(rules, c, series=True) - c
            old, new = off(t - 15 * 60 * MINUTE), off(t + 15 * 60 * MINUTE)
            # A time that is there twice or not at all has the old offset, and the new one is right behind it.
            odd = old != new and off(t) == old and off(t + abs(old - new)) == new
            theirs = [t + off(t), t + (new if odd else off(t))]
        # Of two equal hours the item of the date says which.
        if own in theirs:
            return own
        # A series that came from Thunderbird means what it meant there.
        return theirs[1] if MARK in p else theirs[0]
    inside = {}
    for a in m["attachments"]:
        if a["message"] and APPOINTMENT(0x8228) in a["message"]["props"]:
            inside[utc_of(a["message"]["props"][APPOINTMENT(0x8228)])] = a["message"]["props"]
    out = []
    gone = {d.date() for d in seen["deleted"]}
    horizon = horizon_of(seen["start"])
    ruled = list(recur.pattern_dates({**seen, "exceptions": []}, horizon))
    for begin, finish, _ in ruled:
        assert begin.date() not in gone
        out.append((begin, finish, True, says) if days else (to_utc(begin) + seconds[0], to_utc(finish) + seconds[1], False, says))
    for x in seen["exceptions"]:
        if (x["original"] if days else to_utc(x["original"])) > horizon:
            continue        # a series without an end has dates with minutes of their own for 60 years
        own = dict(says)
        for name, key in (("subject", "title"), ("location", "place"), ("busy", "busy")):
            if name in x:
                own[key] = x[name]
        q = inside.get(to_utc(x["original"]), {})
        if "meeting" in x:
            own["off"] = bool(x["meeting"] & 4)
        if APPOINTMENT(0x8217) in q:
            own["off"] = bool(q[APPOINTMENT(0x8217)] & 4)
        if q.get(APPOINTMENT(0x8206)) or x.get("body"):
            own["text"] = q.get("0x1000") or ""
        own["importance"] = q.get("0x0017", own["importance"])
        own["class"] = q.get("0x0036", own["class"])
        on = bool(x["reminder"]) if "reminder" in x else says["reminder"] is not None
        own["reminder"] = (x["delta"] if "delta" in x else p.get(COMMON(0x8501))) if on else None
        whole = bool(x["allday"]) if "allday" in x else days
        out.append((x["start"], x["end"], True, own) if whole else (to_utc(x["start"], utc_of(q.get(APPOINTMENT(0x820D)))), to_utc(x["end"], utc_of(q.get(APPOINTMENT(0x820E)))), False, own))
    return sorted(out, key=lambda d: (d[0], d[2]))


def day_near(utc, zone):
    """The day that begins at this moment in the zone of the item."""
    rules = recur.read_zone(zone)
    for n in (-1, 0, 1):
        day = datetime.datetime(utc.year, utc.month, utc.day) + n * DAY
        if recur.zone_utc(rules, day) == utc:
            return day
    raise ValueError("no midnight")


def task_dates(p):
    start, due = utc_of(p.get(TASK(0x8104))), utc_of(p.get(TASK(0x8105)))
    says = {"title": text_of(p.get("0x0037")) or "", "class": p.get("0x0036", 0), "importance": p.get("0x0017", 1), "text": p.get("0x1000") or "",
            "bare": MARK not in p, "both": (start is not None, due is not None), "state": p.get(TASK(0x8101), 0), "done": p.get(TASK(0x8102), 0), "at": utc_of(p.get(TASK(0x810F))), "reminder at": utc_of(p.get(COMMON(0x8502))) if p.get(COMMON(0x8503)) else None}
    pattern = blob(p.get(TASK(0x8116)))
    if pattern is None:
        return [(start or due, due or start, True, says)]
    seen = recur.read_pattern(pattern)
    first = start or due
    # Outlook 16 has a moved date of a task on its new day, unless that day has a date of the pattern.
    days = {d for d, _, _ in recur.pattern_dates({**seen, "from": 0, "to": 0}, horizon_of(first))} | {d for d in seen["modified"] if d <= horizon_of(first)}
    return [(d, d + (due - first if due else 0 * DAY), True, says) for d in sorted(days) if d >= first]


# --- Compared -------------------------------------------------------------------------------------

def level(priority):
    n = int(priority or 0)
    return 2 if 1 <= n <= 4 else 0 if n >= 6 else 1


def exported_says(file, p, start, is_day):
    """The same words from the text."""
    out = {"title": plain(p.value("SUMMARY") or ""), "class": {"PRIVATE": 2, "CONFIDENTIAL": 3}.get(p.value("CLASS"), 0), "importance": level(p.value("PRIORITY")), "text": plain(p.value("DESCRIPTION") or "")}
    triggers = [a.one("TRIGGER") for a in p.parts if a.kind == "VALARM"]
    if p.kind == "VTODO":
        done = p.value("COMPLETED")
        out |= {"status": p.value("STATUS"), "percent": p.value("PERCENT-COMPLETE"), "at": moment(done) if done else None, "triggers": triggers}
    else:
        status = p.value("STATUS")
        out |= {"place": plain(p.value("LOCATION") or ""), "free": p.value("TRANSP") == "TRANSPARENT", "off": status == "CANCELLED", "maybe": status == "TENTATIVE", "triggers": triggers}
    return out


def before(trigger, length):
    """How many minutes before the start a reminder comes. Fixed times give the time."""
    _, parameters, value = trigger
    if parameters.get("VALUE") == "DATE-TIME":
        return moment(value)
    m = re.fullmatch(r"([+-]?)P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?", value)
    if not m:
        raise ValueError("a trigger " + value)
    size = datetime.timedelta(weeks=int(m[2] or 0), days=int(m[3] or 0), hours=int(m[4] or 0), minutes=int(m[5] or 0), seconds=int(m[6] or 0))
    size = size if m[1] == "-" else -size
    return size - length if parameters.get("RELATED") == "END" else size


def lines_equal(a, b):
    return re.sub(r"\r\n|\r", "\n", a).rstrip("\n") == re.sub(r"\r\n|\r", "\n", b).rstrip("\n")


def day_here(t, is_day):
    """Outlook has the day of a task on the clock of this computer, and the time is in a field."""
    return t if is_day or t is None else datetime.datetime.combine(pim.pimgen.here(t).date(), datetime.time())


def moved_days(found, file):
    """{number of a date in found: days} of a task for every day whose dates move to another day here only in a part of the year.

    Outlook adds one day for each date. The time of the task can be the day before here in winter and the same day in summer, so then
    one of the two is a day off. CONVERSION-FIDELITY.md names it, and the import reports it (series-dates-unchecked)."""
    main = next((f[3] for f in found if not f[3].all("RECURRENCE-ID")), None)
    if main is None or main.kind != "VTODO" or len(main.all("RRULE")) != 1 or main.all("RDATE"):
        return {}
    rule = dict(part.split("=") for part in main.value("RRULE").split(";"))
    if rule.pop("FREQ") != "DAILY" or rule.pop("INTERVAL", "1") != "1" or rule.keys() - {"COUNT", "UNTIL", "WKST"}:
        return {}
    start, to_utc, is_day = file.time(main.one("DTSTART") or main.one("DUE"))
    if is_day:
        return {}
    first, out = None, {}
    for i, (begin, _, _, part) in enumerate(found):
        if part is not main:
            continue
        clock = next(c for n in (-1, 0, 1) if to_utc(c := datetime.datetime.combine(begin.date() + n * DAY, start.time())) == begin)
        here = day_here(begin, False)
        first = first or (clock.date(), here)
        if days := first[1] + (clock.date() - first[0]) - here:
            out[i] = days
    return out if all(abs(d) == DAY for d in out.values()) else {}


def own_title(says, fields, day=None):
    """The title that the source had: a field keeps it when the import put "Canceled: " in front of it, or Outlook cut it off."""
    now = says["title"]
    for own in (day and fields.get(f"Title on {moment(day[:8]):%Y-%m-%d}"), fields.get("Title")):
        if own and any(now == whole or len(now) >= 255 and whole.startswith(now) for whole in [own] + ["Canceled: " + own] * bool(says.get("off"))):
            return own
    return now


def compare_date(kind, wanted, found, file, fields, moved=0 * DAY):
    (start, end, is_day, says), (begin, finish, was_day, part) = wanted, found
    wrong = []
    got = exported_says(file, part, begin, was_day)
    if kind == "VTODO":
        begin, finish = (t and t + moved for t in (day_here(begin, was_day), day_here(finish, was_day)))
        if not part.all("DUE") and finish is not None and was_day:
            finish = begin
        if (start, end) != (begin, finish):
            wrong.append(f"day {start} to {end}, but {begin} to {finish}")
        status = {0: None, 1: "IN-PROCESS", 2: "COMPLETED"}.get(says["state"], None)
        words = {got["status"], None} & {"NEEDS-ACTION", None} if says["state"] == 0 else None
        if not fields.get("Status") and not (says["state"] == 2 and got["percent"] == "100" and got["status"] is None) and not (says["state"] == 2 and got["at"]) and got["status"] != status and not (words and got["status"] in words) \
                and not (says["state"] == 1 and got["status"] is None and got["percent"] not in (None, "0")):
            wrong.append(f"state {says['state']}, but {got['status']}")
        if says["state"] == 4 and fields.get("Status") == "Cancelled" and got["status"] != "CANCELLED":
            wrong.append("not cancelled")
        percent = str(round(says["done"] * 100))
        if not fields.get("Percent complete") and (got["percent"] or "0") != percent and not (says["state"] == 2 and got["percent"] is None):
            wrong.append(f"{percent} percent, but {got['percent']}")
        day_of = lambda t: None if t is None else pim.pimgen.here(t).date()
        if day_of(says["at"]) != day_of(got["at"]):
            wrong.append(f"finished {says['at']}, but {got['at']}")
        if says["reminder at"] and not got["triggers"]:
            wrong.append("no reminder")
        if "Status" not in fields and "Percent complete" not in fields and says["state"] == 2 and says["bare"] and (got["status"], got["percent"]) != ("COMPLETED", "100"):
            wrong.append(f"finished, but {got['status']} {got['percent']}")
        if says["bare"] and says["reminder at"] and not fields.get("Reminder") and says["reminder at"] not in [t for t in (before(t, datetime.timedelta()) for t in got["triggers"]) if isinstance(t, datetime.datetime)] and not part.all("RRULE"):
            wrong.append(f"a reminder at {says['reminder at']}")
        if says["bare"] and (says["both"] != (bool(part.all("DTSTART")), bool(part.all("DUE")))) and says["both"] != (False, False):
            wrong.append("start and due")
    else:
        early = fields.get("End" + (f" on {moment(date[:8]):%Y-%m-%d}" if (date := part.value("RECURRENCE-ID")) else ""))
        if early and finish < begin:                            # Outlook cannot have this, and a field says it
            end = datetime.datetime.strptime(early, "%Y-%m-%d %H:%M:%S UTC")
        if (start, end, is_day) != (begin, finish, was_day):
            wrong.append(f"{start} to {end}{' days' * is_day}, but {begin} to {finish}{' days' * was_day}")
        if (says["busy"] == 0) != got["free"] and not fields.get("Show time as"):
            wrong.append(f"busy {says['busy']}, free {got['free']}")
        if says["off"] != got["off"]:
            wrong.append(f"cancelled {says['off']}, but {got['off']}")
        if (says["busy"] == 1) != got["maybe"] and not says["off"]:
            wrong.append(f"busy {says['busy']}, tentative {got['maybe']}")
        if says["place"] != got["place"]:
            wrong.append("another place")
        if says["reminder"] is not None and not fields.get("Reminder"):
            fires = [before(t, finish - begin) for t in got["triggers"]]
            line = part.one("DTSTART")
            zone = file.zones.get(line[1].get("TZID"))
            here = lambda t: recur.to_utc(t, "floating")
            if was_day or not zone and not line[2].endswith("Z"):
                at = lambda f: here((begin if was_day else pim.pimgen.here(begin)) - f)
            elif zone:
                offset = next(o for o in zone.offsets if zone.offset(begin) == o)
                at = lambda f: zone.utc(begin + offset * MINUTE - f)
            else:
                at = lambda f: begin - f

            def fits(f):
                """Outlook counts the time that goes by. Thunderbird goes back on the clock."""
                first = here(start) if was_day else start
                wanted = first - says["reminder"] * MINUTE
                return f == wanted if isinstance(f, datetime.datetime) else f == says["reminder"] * MINUTE or at(f) == wanted
            wanted = (here(start) if was_day else start) - says["reminder"] * MINUTE
            if wanted > datetime.datetime.now(datetime.timezone.utc).replace(tzinfo=None) and not any((f if isinstance(f, datetime.datetime) else at(f)) == wanted for f in fires):
                fields.setdefault("other hour", []).append(start)
            if not any(map(fits, fires)):
                wrong.append(f"a reminder {says['reminder']} minutes before, but {fires}")
        if says["reminder"] is None and got["triggers"] and not fields.get("off before"):
            wrong.append("a reminder that is off")
    title = own_title(says, fields, part.value("RECURRENCE-ID"))
    if title != got["title"]:
        wrong.append(f"title {title[:40]!r}, but {got['title'][:40]!r}")
    for key in ("class", "importance"):
        if says[key] != got[key]:
            wrong.append(f"{key} {says[key]}, but {got[key]}")
    if not lines_equal(says["text"], got["text"]):
        wrong.append("another text")
    return wrong


# Values that are compared above, or that say nothing to the user. What is not here must be in the file.
COMPARED = {"0x0037", "0x1000", "0x1013", "0x0017", "0x0036", "0x3007", "0x3008", APPOINTMENT(0x8208), APPOINTMENT(0x8205), APPOINTMENT(0x820D), APPOINTMENT(0x820E), APPOINTMENT(0x8215), APPOINTMENT(0x8216),
            APPOINTMENT(0x8217), COMMON(0x8501), COMMON(0x8503), COMMON(0x8560), PUBLIC + "Keywords", TASK(0x8101), TASK(0x8102), TASK(0x8104), TASK(0x8105), TASK(0x810F), TASK(0x8116), TASK(0x811C)}
TECHNICAL = {
    "0x001A": "the kind of item", "0x0002": "delivery", "0x0070": "the title again", "0x1080": "the icon", "0x0E07": "read, unsent", "0x0E17": "a state", "0x0E08": "size", "0x0E20": "size", "0x0E1B": "has files", "0x6604": "size",
    "0x0071": "a key", "0x300B": "a key", "0x67F2": "a row", "0x67F3": "a row", "0x1016": "which text is the main one", "0x3FDE": "a code page", "0x0026": "follows from the importance", "0x0039": "when it was made, again",
    "0x0E06": "when it was made, again", "0x0060": "the start again", "0x0061": "the end again", "0x0E03": "people again", "0x0E04": "people again", "0x0E02": "people again", "0x0063": "asks for answers",
    MARK: "the note of the import", COMMON(0x8506): "private again", COMMON(0x8510): "how it is opened", COMMON(0x8502): "the reminder again", COMMON(0x8516): "the start again", COMMON(0x8517): "the end again", COMMON(0x8540): "the list of fields",
    COMMON(0x8518): "not given to anybody", TASK(0x8129): "not given to anybody", TASK(0x8126): "repeats", TASK(0x8109): "repeats", APPOINTMENT(0x8223): "repeats", APPOINTMENT(0x8231): "repeats", APPOINTMENT(0x8232): "the pattern in words",
    APPOINTMENT(0x8234): "the zone in words", APPOINTMENT(0x8235): "the start again", APPOINTMENT(0x8236): "the end again", APPOINTMENT(0x8241): "always the same", APPOINTMENT(0x825E): "the zone, compared by the times",
    APPOINTMENT(0x825F): "the zone, compared by the times", APPOINTMENT(0x8260): "the zone, compared by the times", APPOINTMENT(0x8233): "the zone, compared by the times", APPOINTMENT(0x8213): "the length again", APPOINTMENT(0x8206): "the text",
    APPOINTMENT(0x822B): "the people", APPOINTMENT(0x8228): "which date", APPOINTMENT(0x8207): "copied, or asks for an answer", APPOINTMENT(0x8238): "people again", APPOINTMENT(0x823B): "people again", APPOINTMENT(0x823C): "people again", MEETING % 0x24: "the kind", MEETING % 0x26: "the kind"}
AUTHOR = {f"0x{n:04X}" for n in (0x42, 0x64, 0x65, 0x41, 0x3B, 0xC1A, 0xC1E, 0xC1F, 0xC19, 0xC1D, 0x5D01, 0x5D02, 0x5D0A, 0x5D0B, 0x3F, 0x40, 0x75, 0x76, 0x51, 0x43, 0x44, 0x77, 0x78, 0x52, 0x5D07, 0x5D08)}

# Here 0 and a missing value are the same (MS-OXCMSG, MS-OXOCAL, MS-OXOTASK, MS-OXOFLAG and MS-OXORMDR). Everywhere else 0 is a value.
NOTHING = {"0x0023", "0x0029", "0x002B", "0x0C17", "0x0E01", "0x0E2B", "0x1090", "0x1095", *map(COMMON, (0x850E, 0x851C)), MEETING % 5, MEETING % 0xA,
           *map(APPOINTMENT, (0x8200, 0x8201, 0x8214, 0x8218, 0x8229, 0x823A, 0x8240, 0x8244, 0x8256, 0x8257, 0x8259, 0x825A)), *map(TASK, (0x8103, 0x8107, 0x8119, 0x811B, 0x8124, 0x812A))}


def is_nothing(key, value):
    """An empty text, or 0 where that is no value. In a field that somebody made it is an answer."""
    return value in ("", None) and not is_own(key) or isinstance(value, (bool, int)) and value == 0 and key in NOTHING


def is_own(key):
    return key.startswith(PUBLIC) and not key.startswith(FIELD) and key not in (MARK, PUBLIC + "Keywords")


def kept_lines(part):
    out = {}
    lines = part.all("X-CONTINUMAIL-VALUE")
    if len(lines) > 1:
        raise ValueError("Thunderbird keeps only one line of a name")
    for value in lines[0][2].split("|") if lines else []:
        guid, name, kind, data = value.split("/", 3)
        out[(guid, name)] = (int(kind, 16), base64.b64decode(data))
    return out


def as_line(key, value):
    """The place and the bytes that a kept value must have."""
    if key.startswith("{"):
        guid, _, name = key[1:].partition("}:")
        place = (guid.replace("-", ""), name[2:] if re.fullmatch("0x[0-9A-F]{4}", name) else "=" + urllib.parse.quote(name, safe="-_.~"))
    else:
        place = ("0" * 32, key[2:])
    if isinstance(value, bool):
        data = struct.pack("<I", value)
    elif isinstance(value, int):
        data = struct.pack("<i", value)
    elif isinstance(value, float):
        data = struct.pack("<d", value)
    elif isinstance(value, dict):
        data = blob(value)
    else:
        data = value
    return place, data


def has_kept(kept, key, value):
    place, data = as_line(key, value)
    if place not in kept:
        return False
    kind, found = kept[place]
    if data is None:                                            # a text without letters
        return kind == 0x1F and found == b""
    if isinstance(data, str):
        return found == (struct.pack("<Q", int(data)) if kind == 0x40 else data.encode("utf-16-le"))
    return found == data


def says_field(name, value, parts):
    """Whether a line says what the import had put in a field of its own."""
    if dated := re.fullmatch(r"(.+) on (\d{4})-(\d\d)-(\d\d)", name):
        name, day = dated[1], "".join(dated.groups()[1:])
        parts = [p for p in parts if (p.value("RECURRENCE-ID") or "")[:8] == day]
    name = re.sub(r" \d+$", "", name)
    if name == "Status":
        said = [p.value("STATUS") for p in parts]
        return any(s != "CANCELLED" for s in said) if value == "Not cancelled" else value.upper() in said
    if name == "Time zone" and value == "floating":
        return all("TZID" not in p.one("DTSTART")[1] and not p.value("DTSTART").endswith("Z") for p in parts)
    if name == "Show time as":
        return (value.upper() if value != "Free" else "TRANSPARENT") in [p.value("TRANSP") for p in parts]
    if name in ("Exact start", "Exact end"):
        return f"{moment(parts[0].value('DTSTART' if name == 'Exact start' else 'DTEND')):%Y-%m-%d %H:%M:%S}" == value
    if name == "Category":
        return any(value in items_of(v) for p in parts for _, _, v in p.all("CATEGORIES"))
    if name == "Attendee details":
        return form(split_line(value)) in [form(line) for p in parts for line in p.lines]
    if name in ("Start time", "Due time") and (hour := re.fullmatch(r"(\d{4})-(\d\d)-(\d\d) (\d\d):(\d\d)", value)):
        # A task that Outlook copied has its hour only here, on the clock of this computer. The file says it as the time itself.
        return any((part.value("DTSTART" if name == "Start time" else "DUE") or "") == "{}{}{}T{}{}00".format(*hour.groups()) for part in parts)
    if name == "Reminder":
        return any(collections.Counter(split_line(line) == own for line in value.split("\r\n") for own in a.lines)[True] == len(a.lines) == len(value.split("\r\n")) for p in parts for a in p.parts)
    lines = [(n, plain(v)) for p in parts for n, _, v in p.lines]
    return value in [v for _, v in lines] or value in [f"{n}:{v}" for n, v in lines]


def account(m, parts, joined):
    """What of the item is nowhere: values, people, files, categories."""
    wrong, p = [], m["props"]
    kept = {k: v for part in parts for k, v in kept_lines(part).items()}
    for key, value in p.items():
        if key in COMPARED or key in TECHNICAL or key in AUTHOR or is_nothing(key, value):
            continue
        if key == "0x1009" or has_kept(kept, key, value):
            continue
        if key.startswith(FIELD) and joined:
            continue                                            # judge_source compares every line
        said = {APPOINTMENT(0x8201): "SEQUENCE", APPOINTMENT(0x825A): "X-MICROSOFT-DISALLOW-COUNTER"}.get(key)
        if said and any(part.value(said) not in (None, "0") for part in parts):
            continue
        if key == APPOINTMENT(0x8218) and (value in (1, 5) or any(q.get("PARTSTAT") == {2: "TENTATIVE", 3: "ACCEPTED", 4: "DECLINED"}[value] for part in parts for _, q, _ in part.all("ATTENDEE"))):
            continue
        if key == APPOINTMENT(0x8229) and joined:
            continue
        if key in (MEETING % 3, MEETING % 0x23):
            uid = plain(parts[0].value("UID"))
            data = blob(value)
            whole = blob(p[MEETING % 3]) if key == MEETING % 0x23 and MEETING % 3 in p else None
            if whole and whole[:16] + bytes(4) + whole[20:] == data:
                continue                                        # it follows from the other one, which is looked at too
            if data.hex().upper() == uid.upper() or b"vCal-Uid\x01\0\0\0" + uid.encode() + b"\0" in data or (data[:16] + bytes(4) + data[20:]).hex().upper() == uid.upper():
                continue
        if key.startswith(FIELD) and says_field(key[len(FIELD):], value, parts):
            continue
        wrong.append(f"{key} is nowhere")
    for word in p.get(PUBLIC + "Keywords") or []:
        if not any(word in [w for i in items_of(v) for w in (i, i.translate(pim.pimgen.mailgen.CATEGORY))] for part in parts for _, _, v in part.all("CATEGORIES")):
            wrong.append("a category is missing")
    if html := p.get("0x1013"):
        pages = [hashlib.sha256(urllib.parse.unquote(q["ALTREP"].partition(",")[2]).encode()).hexdigest() for part in parts for _, q, _ in part.all("DESCRIPTION") if "ALTREP" in q]
        if html["sha256"] not in pages:
            wrong.append("the formatted text differs")
    names = {q.get("CN") for part in parts for _, q, _ in part.all("ATTENDEE") + part.all("ORGANIZER")}
    people = {v[7:].lower() for part in parts for name in ("ATTENDEE", "ORGANIZER") for _, _, v in part.all(name)}
    for r in m["recipients"]:
        mail = r.get("address") or ""
        if (mail.lower() not in people if "@" in mail else r["name"] not in names):
            wrong.append("somebody is missing" if mail else "somebody without an address is missing")
    for a in m["attachments"]:
        if a["message"] or a["props"].get("0x7FFD", 0) & 2:
            continue
        data = a["props"].get("0x3701")
        link = a["props"].get("0x370D")
        if data and data.get("size"):
            files = [hashlib.sha256(base64.b64decode(v)).hexdigest() for part in parts for _, q, v in part.all("ATTACH") if q.get("ENCODING") == "BASE64"]
            if data["sha256"] not in files:
                wrong.append("a file is missing")
            tied = [a["props"].get(k) for k in ("0x3712", "0x3713", "0x3714", "0x7FFE")]
            line = "/".join(urllib.parse.quote(str(v), safe="") for v in (tied[0] or "", tied[1] or "", tied[2] or 0, int(bool(tied[3])))) if any(tied) else None
            if data["sha256"] in files and not any(q.get("X-CONTINUMAIL-PICTURE") == line and hashlib.sha256(base64.b64decode(v)).hexdigest() == data["sha256"]
                                                   for part in parts for _, q, v in part.all("ATTACH") if q.get("ENCODING") == "BASE64"):
                wrong.append("a file has lost its place in the text")
        elif link and not any(v == link for part in parts for _, _, v in part.all("ATTACH")):
            wrong.append("a link is missing")
    return wrong


PRIORITY = {2: ("1",), 1: (None, "5"), 0: ("9",)}


def judge_part(m, part, series=None):
    """One item of Outlook, or one changed date of it, and the part that must say the same. Without a note of the import."""
    wrong, p = [], m["props"]
    own = {**(series["props"] if series else {}), **p}
    fields = {k[len(FIELD):] for k in own if k.startswith(FIELD)}
    if len({(n, str(q), v) for n, q, v in part.lines}) < len(part.lines):
        wrong.append("a line twice")
    for name, key in (("CREATED", "0x3007"), ("LAST-MODIFIED", "0x3008")):
        at = utc_of(p.get(key))
        if at and part.value(name) != f"{at:%Y%m%dT%H%M%SZ}":
            wrong.append(f"{name} {part.value(name)}, but {at}")
    key = blob(p.get(MEETING % 3))
    if not series and key and not any(key[16:20]) and b"vCal-Uid" not in key and plain(part.value("UID")).upper() != key.hex().upper():
        wrong.append("not the ID of the meeting")
    titles = [(text_of(q["props"].get("0x0037")) or "").strip() or "Reminder" for q in (m, series) if q] + [plain(part.value("SUMMARY") or "")]
    if not any(f.startswith("Reminder") for f in fields) and any(a.value("ACTION") != "DISPLAY" or plain(a.value("DESCRIPTION")) not in titles for a in part.parts):
        wrong.append("a reminder that nobody made")
    if part.kind == "VTODO" and own.get(TASK(0x8101)) == 1 and part.value("STATUS") != "IN-PROCESS" and not fields & {"Status", "Percent complete"}:
        wrong.append("not in process")
    if "Priority" not in fields and part.value("PRIORITY") not in PRIORITY[own.get("0x0017", 1)]:
        wrong.append(f"PRIORITY {part.value('PRIORITY')}")
    if part.value("X-MICROSOFT-DISALLOW-COUNTER") not in (None, "TRUE"):
        wrong.append("other times")
    if (own.get(APPOINTMENT(0x8201)) or 0) != int(part.value("SEQUENCE") or 0) and "Sequence number" not in fields:
        wrong.append(f"SEQUENCE {part.value('SEQUENCE')}")

    # Everybody, once, with the part and the answer. A date has the people of the series that it does not name itself.
    who = lambda r: (r.get("address") or "").lower() if "@" in (r.get("address") or "") else r["name"]
    rows = {(who(r), bool(r["props"].get("0x5FFD", 0) & 2)): r for r in m["recipients"]}
    if series:
        leads = any(k[1] for k in rows)
        rows = {**{k: r for k, r in ((( who(r), bool(r["props"].get("0x5FFD", 0) & 2)), r) for r in series["recipients"]) if not (k[1] and leads) and k not in rows}, **rows}
    rows = {k: r for k, r in rows.items() if not r["props"].get("0x5FFD", 0) & 0x20}
    state, answer = own.get(APPOINTMENT(0x8217), 0), own.get(APPOINTMENT(0x8218), 0)
    said = {(v[7:].lower() if "@" in v else q.get("CN"), n == "ORGANIZER"): (q, v) for n in ("ATTENDEE", "ORGANIZER") for _, q, v in part.all(n)}
    details = [form(split_line(v)) for k, v in own.items() if k.startswith(FIELD + "Attendee details")]
    for key, r in rows.items():
        if key not in said:
            wrong.append("somebody is missing in this part")
            continue
        q, v = said[key]
        if key[1] or form(("ATTENDEE", q, v)) in details:
            continue
        kind = r["props"].get("0x0C15", 1) & 15
        if {"OPT-PARTICIPANT": 2, "NON-PARTICIPANT": 3}.get(q.get("ROLE"), 1) != kind:
            wrong.append(f"kind {kind}, but {q.get('ROLE')}")
        may = {r["props"].get("0x5FFF", 0)} | ({answer} if state & 2 else set())
        if {"TENTATIVE": 2, "ACCEPTED": 3, "DECLINED": 4}.get(q.get("PARTSTAT"), 0) not in {a if a in (2, 3, 4) else 0 for a in may}:
            wrong.append(f"answer {may}, but {q.get('PARTSTAT')}")
    if rows and {k for k in said if k not in rows and not (not k[1] and (k[0], True) in rows)} and not (state and all(k[1] for k in said if k not in rows)):
        wrong.append("somebody who is not in the PST")

    files = [a["props"] for a in m["attachments"] if not a["message"]]
    if series and not files and not p.get("0x0E1B"):
        return wrong                                            # those of the series, or none: judged by all parts together
    for a in files:
        if (data := a.get("0x3701")) and data.get("size") and data["sha256"] not in [hashlib.sha256(base64.b64decode(v)).hexdigest() for _, q, v in part.all("ATTACH") if q.get("ENCODING") == "BASE64"]:
            wrong.append("a file is missing in this part")
    return wrong


def judge_next(m, dates, file, uid):
    """The reminder that comes next, as the text says it, must be the one that Outlook has."""
    p = m["props"]
    at = utc_of(p.get(COMMON(0x8560)))
    if not at or not p.get(COMMON(0x8503)) or p.get(APPOINTMENT(0x8217), 0) & 4:
        return []
    main = next((q for q in file.groups[uid] if not q.all("RECURRENCE-ID")), file.groups[uid][0])
    ack = main.value("X-MOZ-LASTACK")
    later = {}
    for name, _, value in main.lines:
        if name.startswith("X-MOZ-SNOOZE-TIME"):
            later[name[18:]] = moment(value)
    fires = []
    for start, _, is_day, q in dates:
        begin = recur.to_utc(start, "floating") if is_day else start
        for a in q.parts:
            if (size := before(a.one("TRIGGER"), datetime.timedelta())) is not None:
                fires.append(size if isinstance(size, datetime.datetime) else begin - size)
    if later:
        return [] if at in [v.replace(second=v.second) for v in later.values()] or at.replace(microsecond=0) in later.values() else [f"put off to {later}, but {at}"]
    if not ack and not any(key.startswith(FIELD + "Reminder") for key in p) and fires and min(fires) < at - 61 * MINUTE:
        return [f"nothing says that the reminders before {at} are over"]
    left = sorted(f for f in fires if not ack or f > moment(ack))
    if not left or abs(left[0] - at) > 61 * MINUTE:
        return [] if any(key.startswith(FIELD + "Reminder") for key in p) or any(abs(f - at) < MINUTE for f in fires) and not ack else [f"the next reminder at {at}, but {left[:1]}"]
    return []


def in_groups(messages, file):
    """({ID: messages}, {ID: dates}, what is only on one side)"""
    wrong = []
    # Items that were one event are one again. Without the note each is alone, and its title and first date name it.
    groups, texts = collections.defaultdict(list), {}
    for uid, parts in file.groups.items():
        texts[uid] = file.dates(uid)
    marks = {m["node"]: re.search("^uid=(.*)$", m["props"].get(MARK, ""), re.M) for m in messages}
    free = [uid for uid in file.groups]
    for m in messages:
        mark = marks[m["node"]]
        if mark and mark[1] in file.groups:
            groups[mark[1]].append(m)
            continue
        dates = pst_dates(m)
        fields = {k[len(FIELD):]: v for k, v in m["props"].items() if k.startswith(FIELD)}
        title = own_title({"title": text_of(m["props"].get("0x0037")) or dates[0][3]["title"], "off": (m["props"].get(APPOINTMENT(0x8217)) or 0) & 4}, fields)
        kind = "VTODO" if m["class"].startswith("IPM.Task") else "VEVENT"
        fits = [u for u in free if u not in groups and file.groups[u][0].kind == kind and plain(file.groups[u][0].value("SUMMARY") or "") == title and len(texts[u]) == len(dates) and texts[u][0][0] == dates[0][0]]
        fits = fits or [u for u in free if u not in groups and plain(file.groups[u][0].value("SUMMARY") or "") == title]
        if not fits:
            wrong.append((title, "is missing in the file"))
            continue
        groups[fits[0]].append(m)
    for uid in file.groups:
        if uid not in groups:
            wrong.append((uid, "is not in the PST"))
    return groups, texts, wrong


def judge_pst(messages, file, unchecked=lambda uid: False):
    """[(title, what)] for every date and value of the PST that the file does not have, and the other way round.

    unchecked: whether the import says of this item alone that its dates were not checked."""
    groups, texts, wrong = in_groups(messages, file)
    for uid, ms in groups.items():
        parts = file.groups[uid]
        title = plain(parts[0].value("SUMMARY") or "")
        wanted = []
        for m in ms:
            fields = {k[len(FIELD):]: v for k, v in m["props"].items() if k.startswith(FIELD)}
            if re.search("^reminder=0 ", m["props"].get(MARK, ""), re.M):
                fields["off before"] = True                     # it is over, and Thunderbird knows that too
            wanted += [(d, fields) for d in pst_dates(m)]
        wanted.sort(key=lambda d: (d[0][0] or datetime.datetime.min, d[0][2]))
        found = texts[uid]
        repeats = any(p.all("RRULE") for p in parts)
        if repeats and len(ms) > 1:                            # one date as an item of its own can be later than the series is looked at
            wanted = [d for d in wanted if (d[0][0] or HORIZON) <= HORIZON]
            found = [f for f in found if (f[0] or HORIZON) <= HORIZON]
        whole = {m["props"].get(COMMON(0), None) for m in ms} and all(MARK in m["props"] for m in ms)
        if len(wanted) != len(found) and not (parts[0].kind == "VTODO" and whole and repeats):
            wrong.append((title, f"{len(wanted)} dates in the PST, {len(found)} in the file"))
            continue
        if parts[0].kind == "VTODO" and repeats and whole:
            # A finished date of a task is an item of its own, and one that repeats goes on from its current date.
            # Of a rule that Outlook does not have, the PST has only the first dates ("recurrence-cut-short"). The file has the rule again.
            if len(found) > len(wanted):
                days = {d[0][0] for d in wanted}
                found = [f for f in found if day_here(f[0], f[2]) in days]
                if len(found) != len(wanted):
                    wrong.append((title, f"{len(wanted)} dates in the PST, and the file has {len(found)} of them"))
        moved = moved_days(found, file) if any(MARK in m["props"] for m in ms) else {}
        if moved and not unchecked(uid):
            moved = {}
        pairs = [(f, moved.get(i, 0 * DAY)) for i, f in enumerate(found)]
        if moved:
            pairs.sort(key=lambda p: day_here(p[0][0], p[0][2]) + p[1])
        for (d, fields), (f, days) in zip(wanted, pairs):
            wrong += [(title, f"{d[0]}: {w}") for w in compare_date(parts[0].kind, d, f, file, fields, days)]
        # The dates of the next 20 years that the clock moves have the moment of their reminder. The report says that there are more.
        promised = datetime.datetime.now() + 20 * 365 * DAY
        for (d, fields), _ in zip(wanted, found):
            if (late := [t for t in fields.pop("other hour", []) if t < promised]) and MARK not in ms[0]["props"]:
                wrong.append((title, f"reminders at another hour for {len(late)} dates, first {late[0]}"))
        wrong += [(title, "DTSTAMP is not the last change") for q in parts if q.value("DTSTAMP") != (q.value("LAST-MODIFIED") or q.value("DTSTAMP"))]
        for m in ms if not whole else []:
            main = next((q for q in parts if not q.all("RECURRENCE-ID")), parts[0])
            wrong += [(title, w) for w in judge_part(m, main) + (judge_next(m, found, file, uid) if main.kind == "VEVENT" else [])]
            for a in m["attachments"]:
                if a["message"] and (was := utc_of(a["message"]["props"].get(APPOINTMENT(0x8228)))):
                    of = [q for q in parts if (line := q.one("RECURRENCE-ID")) and (lambda t: (recur.to_utc(t[0], "floating") if t[2] else t[1](t[0])))(file.time(line)) == was]
                    wrong += [(title, "changed date: " + w) for w in (judge_part(a["message"], of[0], m) if of else ["is no part of its own"])]
        for m in ms:
            wrong += [(title, w) for w in account(m, parts, whole)]
            for a in m["attachments"]:
                if a["message"]:
                    inner = {**a["message"], "props": {k: v for k, v in a["message"]["props"].items() if m["props"].get(k) != v}}
                    wrong += [(title, "changed date: " + w) for w in account(inner, parts, whole)]
    return wrong


# --- A run ----------------------------------------------------------------------------------------

def export(exporter, pst, target, me):
    run = subprocess.run([*tools.command(exporter), str(pst), str(target), *([me] if me else [])], capture_output=True, timeout=300)
    if run.returncode:
        raise RuntimeError(run.stderr.decode("utf-8", "replace")[-800:])
    return json.loads(run.stdout.decode("utf-8"))


def messages_of(dump, path):
    return [m for m in dump["messages"] if m["folder"] == path and m["class"].startswith(("IPM.Appointment", "IPM.Task"))]


ALLOWED = {"calendar-attachment-inside", "calendar-picture-hidden",                       # open: whether Thunderbird shows such a file
           "calendar-time-without-zone"}                        # said of times that are right, see File.look

# What an export kept of Outlook, as Thunderbird has it: fields that somebody made with Yes, No, 0, 0.0 and no text, and a zero that no document explains.
OF_OUTLOOK = "|".join([*(f"0002032900000000c000000000000046/={name}/{value}" for name, value in (
    ("Paid", "000B/AQAAAA=="), ("Unpaid", "000B/AAAAAA=="), ("Count", "0003/AAAAAA=="), ("Zero", "0005/AAAAAAAAAAA="), ("Remark", "001F/"))), "{}/0003/AAAAAA=="])
OWN_FIELD = "a field of your own"


def more(kind):
    """The cases of pim_cases.py, and some that only matter on the way back."""
    ev, cases = pim_cases.ev, pim_cases.KINDS[kind]
    # A hidden file that no text shows comes into sight with the import, so it is not the same again. pim.py checks it.
    cases = {k: [{**i, "files": [f for f in i["files"] if f.get("shown", True)]} if isinstance(i, dict) and i.get("files") else i for i in v] if isinstance(v, list) else v for k, v in cases.items()}
    if kind == "tasks":
        return {**cases, "tasks": cases["tasks"] + [pim_cases.td("task with own fields", start="20260316T090000", due="20260316T100000", x=[["X-CONTINUMAIL-VALUE", OF_OUTLOOK.format("0" * 32 + "/6E01")]]),
                                                        pim_cases.td("task until", start="20260316T090000", due="20260316T100000", rule={"freq": "DAILY", "until": "20260320T080000Z"})]}
    return {**cases, "events": cases["events"] + [
        ev("event with own fields", "20260302T110000", "20260302T120000", x=[["X-CONTINUMAIL-VALUE", OF_OUTLOOK.format("0006200200000000c000000000000046/8245")]]),
        ev("series with seconds", "20260302T090017", "20260302T100042", rule={"freq": "DAILY", "count": 5}),
        ev("night with a clock change", "20270327T230000", "20270328T060000", rule={"freq": "DAILY", "count": 3}),
        ev("one date and a clock change", "20271103T090000", "20271103T100000", rule={"freq": "MONTHLY", "count": 1}, alarms=[{"s": -7 * 86400}]),
        ev("in the hour that comes twice", "20271031T023000", "20271031T024500", alarms=[{"s": -900}]),
        ev("in the hour that comes twice, west", "20271107T013000", "20271107T014500", "America/New_York", alarms=[{"s": -900}]),
        ev("a series over both nights", "20270301T023000", "20270301T024500", rule={"freq": "DAILY", "count": 300}, alarms=[{"s": -900}]),
        ev("a series over both nights, west", "20270301T013000", "20270301T014500", "America/New_York", rule={"freq": "DAILY", "count": 300}),
        ev("rules that changed", "20050301T090000", "20050301T100000", "America/New_York", rule={"freq": "WEEKLY", "count": 300}),
        ev("no summer any more", "20130301T090000", "20130301T100000", "Europe/Moscow", rule={"freq": "WEEKLY", "count": 150}),
        ev("meeting of Outlook", "20260302T090000", "20260302T100000", id=pim_cases.EXCHANGE.format("00000000"), org=pim_cases.OLGA, att=[pim_cases.person("Rita Required")])]}


def random_cases(seed, count):
    """Made-up items, the same ones for the same seed."""
    m = gen.Maker(seed, "calendar-out")
    m.tags = []
    events = [m.event() for _ in range(count)]
    for e in events:
        for c in e.get("changed", []):
            if not m.chance(0.1):                               # the others end before they start
                c["end"] = f"{moment(c['start']) + (moment(e['end']) - moment(e['start'])):%Y%m%dT%H%M%S}"
    return {"calendar": {"events": events, "me": "alice@example.com"}, "tasks": {"tasks": [m.task() for _ in range(count)]}}


def import_file(runner, ics, work, me):
    """(run, the PST files) of a profile with this calendar file."""
    profile = work / "profile"
    (profile / "Mail/Local Folders").mkdir(parents=True)
    registry = 'user_pref("calendar.registry.c1.'
    (profile / "prefs.js").write_text("".join(f"{line}\n" for line in (
        'user_pref("mail.accountmanager.accounts", "account1");', 'user_pref("mail.account.account1.server", "server1");', 'user_pref("mail.account.account1.identities", "id1");',
        'user_pref("mail.server.server1.type", "none");', 'user_pref("mail.server.server1.directory-rel", "[ProfD]Mail/Local Folders");', f'user_pref("mail.identity.id1.useremail", "{me or "alice@example.com"}");',
        f'{registry}name", "Again");', f'{registry}type", "ics");', f'{registry}uri", "{Path(ics).resolve().as_uri()}");')), encoding="utf-8")
    run, _, psts = runner.convert(work / "convert", profile=profile)
    return run, psts


def alone(data, uid):
    """The calendar file with only this item."""
    def is_other(part):
        found = re.search(r"^UID:(.*?)\r?$", re.sub(r"\r?\n[ \t]", "", part), re.M)
        return found is None or plain(found[1]) != uid
    return re.sub(r"^BEGIN:(VEVENT|VTODO)\r?\n.*?^END:\1\r?\n", lambda m: "" if is_other(m[0]) else m[0], data.decode("utf-8"), flags=re.M | re.S).encode("utf-8")


def unchecked_in(runner, ics, work, me):
    """Whether an item is of the kind whose dates the import cannot check. The report does not name items, so each is imported alone."""
    def ask(uid):
        folder = work / f"alone-{hashlib.sha256(uid.encode()).hexdigest()[:12]}"
        folder.mkdir(parents=True, exist_ok=True)
        one = folder / "one.ics"
        one.write_bytes(alone(Path(ics).read_bytes(), uid))
        run, _ = import_file(runner, one, folder, me)
        return any(i["code"] == "series-dates-unchecked" for i in run.final.get("issues", []))
    return ask


def judge_import(runner, exporter, name, ics, work, me):
    """[(name, title, what)] for a PST that is made of the calendar file."""
    _, psts = import_file(runner, ics, work, me)
    dump, _ = runner.dump(psts[0], work / "dump")
    file = File(Path(ics).read_bytes())
    messages = [m for m in dump["messages"] if m["class"].startswith(("IPM.Appointment", "IPM.Task"))]
    wrong = [(name, *w) for w in judge_pst(messages, file, unchecked_in(runner, ics, work, me))]
    fields = {k for m in messages for k in m["props"] if k.startswith(FIELD) and "CONTINUMAIL" in k}
    # The ID of a meeting stays there: it is that of one date, or a copy of the item in Thunderbird would have it too. So does a field of an earlier import.
    wrong += [(name, "a kept value is only in a field", str(m["props"].get("0x0037")), part[:200]) for m in messages for k in fields if k in m["props"] for part in m["props"][k].split("|") if not part.startswith(("6ed8da90450b101b98da00aa003f1305/0003/", "0002032900000000c000000000000046/=Thunderbird"))]

    def kept(files):
        return {(p.value("UID"), p.value("RECURRENCE-ID"), key): value for f in files for p in f.items for key, value in kept_lines(p).items()}
    before, after = kept([file]), kept([File(Path(f["file"]).read_bytes()) for f in export(exporter, psts[0], work / "ics", me) if f["file"]])
    return wrong + [(name, key[0], f"the value {key[2]} is {'other' if key in after else 'gone'} after a second import") for key, value in before.items()
                    if after.get(key) != value and not (key not in after and before.get((key[0], None, key[2])) == after.get((key[0], None, key[2])) == value)]     # a date has the values of its series


def run_kind(kind, runner, exporter, work, cases):
    pim.write_profile(kind, cases, work / "profile")
    _, _, psts = runner.convert(work / "convert", profile=work / "profile")
    copy = work / "copy.pst"
    clean = subprocess.run([*runner.cli, "clean-copy", "--input", str(psts[0]), "--output", str(copy)], capture_output=True, timeout=300)
    if clean.returncode:
        return [(kind, "clean-copy", clean.stderr.decode("utf-8", "replace")[-300:])], 0
    wrong, items = [], 0
    for name, pst in (("back", psts[0]), ("outlook", copy)):
        dump, _ = runner.dump(pst, work / name)
        again = [f["file"] and re.findall(b"^UID:.*", Path(f["file"]).read_bytes(), re.M) for f in export(exporter, pst, work / name / "again", cases.get("me"))]
        for folder in export(exporter, pst, work / name / "ics", cases.get("me")):
            messages = messages_of(dump, folder["path"])
            if not messages:
                continue
            items += len(messages)
            if folder["file"] is None:
                wrong.append((name, "file", "is missing"))
                continue
            if re.findall(b"^UID:.*", Path(folder["file"]).read_bytes(), re.M) not in again:
                wrong.append((name, "file", "a second export gives other IDs"))
            try:
                file = File(Path(folder["file"]).read_bytes())
                if file.unsafe and not {"calendar-hour-wrong", "calendar-hour-later"} & {i["code"] for i in folder["issues"]}:
                    wrong.append((name, "Thunderbird would show an hour wrong", str(file.unsafe[:5])))
                if name == "back":
                    wrong += [("source", *w) for w in judge_source(source_items(work / "profile/calendar-data/local.sqlite"), file)]
                    wrong += [("report", i["code"], i["text"]) for i in folder["issues"] if i["code"] not in ALLOWED and OWN_FIELD not in i["text"]]
                    if any(is_own(key) and value not in ("", None) for m in messages for key, value in m["props"].items()) != any(OWN_FIELD in i["text"] for i in folder["issues"]):
                        wrong.append(("report", "own fields", "are not told, or there are none"))
                wrong += [(name, *w) for w in judge_pst(messages, file, unchecked_in(runner, folder["file"], work / name / "alone", cases.get("me")))]
                wrong += judge_import(runner, exporter, name + " import", folder["file"], work / name / "import", cases.get("me"))
            except (ValueError, KeyError) as error:
                wrong.append((name, "file", f"{type(error).__name__}: {error}"))
            if not folder["holds"]:
                wrong.append((name, "check of the file", str(folder["wrong"][:20])))
            if folder["Omitted"]:
                wrong.append((name, "omitted", str(folder["Omitted"])))
    return wrong, items


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    for name in ("--cli", "--validator", "--exporter"):
        parser.add_argument(name, required=True)
    parser.add_argument("--random", type=int, default=0, metavar="COUNT", help="that many made-up events and tasks instead of those of pim_cases.py")
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument("--keep", type=Path, help="a new folder for all files of the run")
    options = parser.parse_args(arguments)
    sys.stdout.reconfigure(encoding="utf-8")
    runner = tools.Tools(options.cli, options.validator)
    total = failed = 0
    kinds = random_cases(options.seed, options.random) if options.random else {kind: more(kind) for kind in ("calendar", "tasks")}
    with tempfile.TemporaryDirectory(prefix="calendar-out-", ignore_cleanup_errors=True) as temp:
        for kind in ("calendar", "tasks"):
            wrong, items = run_kind(kind, runner, options.exporter, (options.keep or Path(temp)) / kind, kinds[kind])
            total, failed = total + items, failed + len(wrong)
            for w in wrong:
                print("FAIL " + " | ".join((kind, *map(str, w))))
    print(f"{total} items, {failed} differences")
    return 1 if failed or not total else 0


if __name__ == "__main__":
    sys.exit(main())
