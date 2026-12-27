# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Compares every stored value of calendars, contacts, tasks and saved searches with the source.

The expected values come from the source and from Microsoft's documents (MS-OXOCAL, MS-OXOTASK, MS-OXOCNTC, MS-OXOSRCH,
MS-OXPROPS), never from what the converter writes. A stored property that no expectation names fails the run, unless
NOT_COMPARED says why. pim_cases.py has the cases, pim_known.json the faults that are known and still there.

    python tools/fidelity/pim.py --cli <Mail2Pst.Cli> --validator <pst-validate>
"""

import argparse
import base64
import calendar
import collections
import concurrent.futures
import datetime
import functools
import json
import re
import struct
import sys
import tempfile
import time
import zlib
import zoneinfo
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent / "fuzz")]

import pimgen
import recur
import tbprofile
import tools
from pimgen import clock, ft

MINUTE, DAY = datetime.timedelta(minutes=1), datetime.timedelta(days=1)
FOREVER = datetime.datetime(4500, 8, 31)        # MS-OXOCAL 2.2.1.15


def names(guid):
    return lambda number: f"{{{guid}-0000-0000-c000-000000000046}}:0x{number:04X}"


APPOINTMENT, TASK, CONTACT, COMMON = map(names, ("00062002", "00062003", "00062004", "00062008"))
MEETING = "{6ed8da90-450b-101b-98da-00aa003f1305}:0x%04X"
PUBLIC = "{00020329-0000-0000-c000-000000000046}:"
FIELD = PUBLIC + "Thunderbird: "

NOT_COMPARED = {
    "0x0071": "made for each item (conversation index)",
    "0x300B": "made for each item (search key)", "0x0E08": "size, counted by the writer", "0x0E20": "size, counted by the writer",
    "0x67F2": "row number inside the PST", "0x67F3": "row version inside the PST", "0x6604": "size of the attachments, counted by the writer",
    PUBLIC + "ContinuMailItem": "a note for the way back that Outlook does not show, and that only an export reads",
}
WINDOWS = {     # Unicode CLDR, windowsZones.xml
    "Europe/Copenhagen": "Romance Standard Time", "America/New_York": "Eastern Standard Time", "Australia/Sydney": "AUS Eastern Standard Time",
    "Asia/Kolkata": "India Standard Time", "Europe/London": "GMT Standard Time", "UTC": "UTC"}


def instead(right, wrong, words):
    """A fault that is known has the same words on every computer, whatever its time zone is."""
    return lambda found: words if found == wrong != right else same(right, found)


def subject(found):
    """The first two letters can say how long the "Re:" of the subject is (MS-PST 2.5.3.1.1.1). None of these has one."""
    return found[2:] if (found or "").startswith("\x01\x01") else found


def raw(value):
    return base64.b64decode(value["base64"])


class Reader(recur.Bytes):
    def bytes(self, size):
        if self.at + size > len(self.data):
            raise ValueError("the data ends too early")
        self.at += size
        return self.data[self.at - size:self.at]

    def text(self, size):
        return self.bytes(2 * size).decode("utf-16-le")

    def ended(self):
        if self.at != len(self.data):
            raise ValueError(f"{len(self.data) - self.at} bytes too many")


# --- Comparison -----------------------------------------------------------------------------------

def same(expected, found):
    """True is not 1 here. An expectation can also be a function that returns what is wrong."""
    if callable(expected):
        try:
            return expected(found)
        except (ValueError, KeyError, TypeError, IndexError, struct.error, UnicodeError) as e:
            return f"cannot be read: {type(e).__name__} {e}"
    if isinstance(expected, bool) != isinstance(found, bool) or expected != found:
        return f"expected {expected!r}, found {found!r}"
    return None


class Maybe:
    """A value that the documents call optional. It may be missing, but not wrong."""

    def __init__(self, value):
        self.value = value


def compare_props(expected, found, where="", series=None):
    """[(key, what is wrong)] for each property that is wrong, missing or not known here. A changed date has the values of its `series`."""
    wrong = []
    for key, value in expected.items():
        optional = isinstance(value, Maybe)
        there = found.get(key, (series or {}).get(key)) if not optional else found.get(key)
        problem = (None if optional else "missing") if key not in found and there is None else same(value.value if optional else value, there)
        if problem:
            wrong.append((where + key, problem))
    wrong += [(where + key, f"not expected: {str(found[key])[:120]}") for key in found if key not in expected and key not in NOT_COMPARED]
    return wrong


def compare_item(expected, found, series=None):
    wrong = compare_props(expected["props"], found["props"], "", series)
    if expected.get("folder") and expected["folder"] != found["folder"]:
        wrong.append(("folder", f"expected {expected['folder']}, found {found['folder']}"))
    wrong += rows("recipient", expected.get("recipients", []), found["recipients"], lambda r: r["props"].get("0x3001"), found["props"])
    wrong += rows("attachment", expected.get("attachments", []), found["attachments"], lambda a: a["props"].get("0x7FFB") or a["props"].get("0x3707"), found["props"])
    return wrong


def rows(kind, expected, found, key, owner):
    if sorted(map(str, map(key, expected))) != sorted(map(str, map(key, found))):
        return [(f"{kind}s", f"expected {[key(e) for e in expected]}, found {[key(f) for f in found]}")]
    wrong, left = [], list(found)
    for number, one in enumerate(expected, 1):
        there = next(f for f in left if str(key(f)) == str(key(one)))
        left.remove(there)
        wrong += compare_props(one["props"], there["props"], f"{kind} {number} ")
        if one.get("message"):
            wrong += [(f"{kind} {number} item {k}", why) for k, why in
                      (compare_item(one["message"], there["message"], owner) if there.get("message") else [("", "missing")])]
        elif there.get("message"):
            wrong.append((f"{kind} {number}", "has an item inside"))
    return wrong


def now(found):
    return None if abs(int(found) / 1e7 - 11644473600 - time.time()) < 3600 else "not the time of the conversion"


def local_midnight(day):
    """Midnight of this computer in UTC. Windows' own clock knows 1970 to 3000, but its rules for the summer hold for all years. The calendar repeats after
    28 years, or 400 where a century lies between."""
    other = day
    while other.year < 1971:
        other = other.replace(year=other.year + 28)
    while other.year > 2900:
        other = other.replace(year=other.year - 400)
    return recur.to_utc(other, "floating") - (other - day)


def digest(data):
    return lambda found: same({"size": len(data), "sha256": pimgen.mailgen.sha(data)}, {k: found[k] for k in ("size", "sha256")})


def zoned(zone, flags, year, named=True):
    """TimeZoneDefinition (MS-OXOCAL 2.2.1.41): the name, the marks, and the same clock as the zone has on every hour of the year."""
    def check(found):
        b = Reader(raw(found))
        major, minor, header, reserved, size = b.take("BBHHH")
        name = b.text(size)
        count = b.take("H")
        if (major, minor, header, reserved) != (2, 1, 6 + 2 * size + 2 - 2, 2) or b.at + 66 * count != len(b.data):
            return f"wrong form: {(major, minor, header, reserved, count)}"
        if named and zone in WINDOWS and name != WINDOWS[zone]:
            return f"zone {name!r}, expected {WINDOWS[zone]!r}"
        rules = recur.read_zone(b.data)
        marks = [r[0] for r in rules if r[0]]
        if marks != [flags]:
            return f"marks {[r[0] for r in rules]}, expected one rule with {flags}"
        return clocks(tuple(r for r in rules if r[0]), zone, year)
    return check


@functools.lru_cache(None)
def clocks(rules, zone, year):
    at = datetime.datetime(year, 1, 1)
    while at.year == year:
        utc = recur.to_utc(at, zone)
        # An hour that is left out or comes twice has no single answer.
        if recur.to_utc(at - 60 * MINUTE, zone) == utc - 60 * MINUTE and recur.to_utc(at + 60 * MINUTE, zone) == utc + 60 * MINUTE and recur.zone_utc(rules, at) != utc:
            return f"{at} is {recur.zone_utc(rules, at)} in UTC, expected {utc}"
        at += 60 * MINUTE
    return None


def zone_struct(zone, year):
    """TimeZoneStruct (MS-OXOCAL 2.2.1.39)"""
    def check(found):
        b = Reader(raw(found))
        bias, standard, daylight, _, *rest = b.take("iiiH8HH8H")
        b.ended()
        return clocks(((2, year, bias, standard, daylight, tuple(rest[:8]), tuple(rest[9:])),), zone, year)
    return check


def zone_text(zone):
    """The text is Windows' own. Its number must be the standard time of the zone."""
    offset = max(recur.to_utc(datetime.datetime(2026, m, 1), zone) - datetime.datetime(2026, m, 1) for m in (1, 7))
    minutes = -round(offset / MINUTE)
    text = f"(UTC{'-' if minutes < 0 else '+'}{abs(minutes) // 60:02}:{abs(minutes) % 60:02})"
    return lambda found: None if found.startswith(text) or (not minutes and found.startswith("(UTC)")) else f"expected {text}..., found {found!r}"


def one_off(name, address):
    """One-Off EntryID (MS-OXCDATA 2.2.5.1)"""
    def check(found):
        return same((name, "SMTP", address), read_one_off(raw(found)))
    return check


def read_one_off(data):
    b = Reader(data)
    if b.bytes(20).hex() != "00000000812b1fa4bea310199d6e00dd010f5402" or b.take("H") != 0 or b.take("H") & ~0x1000 != 0x8001:
        raise ValueError("not a one-off entry")
    parts = b.data[b.at:].decode("utf-16-le").split("\0")
    if len(parts) != 4 or parts[3]:
        raise ValueError("not three texts")
    return tuple(parts[:3])


def fields(values):
    """User-defined fields: the value under its name, and the definition that makes Outlook show it (MS-OXOCFG 2.2.7)."""
    if not values:
        return {}

    def definitions(found):
        b = Reader(raw(found))
        version, count = b.take("HI")
        listed = []
        for _ in range(count):
            flags, kind, dispid = b.take("IHI")
            wide = b.text(b.take("H"))
            texts = [b.bytes(b.take("B")) for _ in range(5)]
            internal = b.take("I")
            while size := b.take("I"):
                b.bytes(size)
            if (flags, kind, dispid, internal, texts[1:]) != (0x45, 8, 0, 0, [b""] * 4):
                return f"definition of {wide!r}: {(flags, kind, dispid, internal, texts[1:])}"
            listed.append(wide)
        b.ended()
        return same((0x103, sorted("Thunderbird: " + n for n in values)), (version, sorted(listed)))
    return {**{FIELD + name: value for name, value in values.items()}, COMMON(0x8540): definitions}


# --- Calendar -------------------------------------------------------------------------------------

class Store(pimgen.Store):
    """Also writes two zones, no end, reminders that were dismissed, HTML, single added dates and changed dates of every kind."""

    def html(self, cal, item, rid, rtz):
        if item.get("html"):
            self.row("cal_parameters", cal_id=cal, item_id=item["id"], recurrence_id=rid, recurrence_id_tz=rtz, key1="DESCRIPTION", key2="ALTREP",
                     value="data:text/html," + pimgen.quote(item["html"]))

    def event(self, cal, e):
        base = "floating" if e.get("allday") else e["tz"]

        def write(item, rid=None):
            start, end = item["start"], item.get("end")
            zone, end_zone = "floating" if item.get("allday") else item["tz"], "floating" if item.get("allday") else item.get("endtz", item["tz"])
            rtz = None if rid is None else base
            self.row("cal_events", cal_id=cal, id=e["id"], time_created=item["created"] * 10**6, last_modified=item["modified"] * 10**6, title=item.get("title", ""),
                     priority=item.get("prio"), privacy=item.get("cls"), ical_status=item.get("status"),
                     flags=self.flags(item, e.get("rule") if rid is None else None, e.get("changed") if rid is None else None),
                     event_start=pimgen.stored(clock(start), zone), event_end=pimgen.stored(clock(end), end_zone) if end else None,
                     event_stamp=item["modified"] * 10**6, event_start_tz=zone, event_end_tz=end_zone if end else None,
                     recurrence_id=rid, recurrence_id_tz=rtz, alarm_last_ack=pimgen.micro(clock(item["ack"])) if item.get("ack") else None)
            self.sides(cal, item, rid, rtz)
            self.html(cal, item, rid, rtz)
            for line in item.get("relations", []):
                self.row("cal_relations", cal_id=cal, item_id=e["id"], recurrence_id=rid, recurrence_id_tz=rtz, icalString=line + "\r\n")
        write(e)
        self.recurrence(cal, e, base)
        for day in e.get("rdates", []):
            self.row("cal_recurrence", item_id=e["id"], cal_id=cal, icalString=f"RDATE;TZID={base}:{day}\r\n")
        for c in e.get("changed", []):
            write(instance(e, c), pimgen.stored(clock(c["day"]), base))


def instance(e, c):
    """The source of one changed date: all that the series has, and what was changed."""
    item = {k: v for k, v in e.items() if k not in ("rule", "deleted", "changed", "rdates", "fields", "issues", "expect")}
    start = clock(c["day"])
    item.update(start=c["day"], end=f"{start + (clock(e['end']) - clock(e['start'])):%Y%m%dT%H%M%S}")
    return {**item, **{k: v for k, v in c.items() if k != "day"}}


def moments(e):
    """(clock start, clock end, start in UTC, end in UTC, zone, zone of the end)"""
    zone = "floating" if e.get("allday") else e["tz"]
    end_zone = "floating" if e.get("allday") else e.get("endtz", zone)
    start = clock(e["start"])
    end = clock(e["end"]) if e.get("end") else start + DAY * bool(e.get("allday"))      # RFC 5545, 3.6.1
    return start, end, recur.to_utc(start, zone), recur.to_utc(end, end_zone), zone, end_zone


def reminder(e, start, end):
    """Minutes before the start, or None. Thunderbird knows several, Outlook one: the first that is still to come."""
    if not e.get("alarms") or e.get("status") == "CANCELLED":
        return None
    a = e["alarms"][0]
    at = clock(a["abs"].rstrip("Z")) if "abs" in a else (end if a.get("end") else start) + datetime.timedelta(seconds=a["s"])
    return round((start - at) / MINUTE)


def reminding(start, signal, minutes):
    """MS-OXORMDR 2.2.1"""
    return {COMMON(0x8501): minutes, COMMON(0x8502): ft(start), COMMON(0x8503): True, COMMON(0x8560): ft(signal)}


def importance(item):
    """RFC 5545, 3.8.1.9: 1 to 4 high, 5 normal, 6 to 9 low, 0 not said"""
    prio = item.get("prio") or 0
    return 1 if prio in (0, 5) else 2 if prio < 5 else 0


def shared(item, kind):
    """What events and tasks have in common."""
    p = {"0x001A": kind, "0x0017": importance(item), "0x0026": 0, "0x0036": {"PRIVATE": 2, "CONFIDENTIAL": 3}.get(item.get("cls"), 0),
         "0x0E07": 1 | (0x10 if item.get("files") or item.get("links") or item.get("changed") else 0), "0x0E17": 0, "0x3FDE": 65001,
         "0x3007": pimgen.mailgen.filetime(item["created"]), "0x3008": pimgen.mailgen.filetime(item["modified"]),
         COMMON(0x8506): item.get("cls") == "PRIVATE"}
    if item.get("title"):
        p["0x0037"] = lambda found: same(item["title"], subject(found))
    if item.get("desc"):
        p["0x1000"] = lambda found: same(item["desc"], found.replace("\r\n", "\n"))       # both programs take either
    if item.get("cats"):
        p[PUBLIC + "Keywords"] = [c.translate(pimgen.mailgen.CATEGORY) for c in item["cats"]]
    p.update(fields(item.get("fields")))
    return p


def attached(item):
    out = []
    for f in item.get("files", []):
        data, dot = pimgen.mailgen.file_bytes(f["data"]), "." + f["name"].rsplit(".", 1)[-1]
        out.append({"props": {"0x3001": f["name"], "0x3701": digest(data), "0x3703": dot, "0x3704": f["name"], "0x3705": 1, "0x3707": f["name"], "0x370B": -1,
                              "0x370E": "application/octet-stream"}})
        if f.get("picture"):                                    # out of the list of files only when the text shows it
            (cid, place, flags, hidden), shown = f["picture"], f.get("shown", True)
            out[-1]["props"].update({k: v for k, v in {"0x3712": cid, "0x3713": place, "0x3714": flags if shown else 0, "0x7FFE": bool(hidden and shown)}.items() if v})
    for link in item.get("links", []):
        name = link.rsplit("/", 1)[-1]
        out.append({"props": {"0x3001": name, "0x3703": "." + name.rsplit(".", 1)[1] if "." in name else None, "0x3704": name, "0x3705": 7, "0x3707": name, "0x370B": -1, "0x370D": link, "0x370E": "application/octet-stream"}})
    return out


ANSWERS = {"ACCEPTED": 3, "DECLINED": 4, "TENTATIVE": 2}


def people(e):
    """MS-OXOCAL 2.2.4.10. The organizer is an attendee who needs no answer."""
    out, shown = [], {1: [], 2: [], 3: []}
    everybody = [(e["org"], True)] if e.get("org") and e["org"]["mail"] else []
    everybody += [(a, False) for a in e.get("att", []) if not e.get("org") or a["mail"] != e["org"]["mail"]]
    for p, organizer in everybody:
        name = p.get("name") or p["mail"]
        kind = 1 if organizer else 3 if p.get("type") in ("ROOM", "RESOURCE") else 2 if p.get("role") in ("OPT-PARTICIPANT", "NON-PARTICIPANT") else 1
        shown[kind].append(name)
        out.append({"props": {"0x0C15": kind, "0x0FFE": 6, "0x0FFF": one_off(name, p["mail"]), "0x3001": name, "0x3002": "SMTP", "0x3003": p["mail"] or None, "0x3900": 0,
                              "0x5FF6": name, "0x5FF7": one_off(name, p["mail"]), "0x5FFD": 3 if organizer else 1, "0x5FFF": 0 if organizer else ANSWERS.get(p.get("part"), 0)}})
    return out, {tag: "; ".join(shown[kind]) for tag, kind in (("0x0E04", 1), ("0x0E03", 2), ("0x0E02", 3)) if shown[kind]}


def shown_title(e):
    """Outlook has the word in the title of a meeting that was cancelled, and the converter does the same for every event."""
    title = e.get("title") or ""
    return title if e.get("status") != "CANCELLED" or re.match("cancell?ed:", title, re.I) else "Canceled: " + title


def own_titles(e):
    """The fields that keep the title without that word, of the event and of its changed dates."""
    word = lambda x: shown_title(x) != (x.get("title") or "")
    out = {"Title": e["title"]} if word(e) and e.get("title") else {}
    for c in e.get("changed") or []:
        i = instance(e, c)
        if word(i) and (not word(e) or i["title"] != e["title"]):
            out[f"Title on {clock(c['day']):%Y-%m-%d}"] = i["title"]
    return out


def event(e, folder=None, date=False):
    source, e = e, {**e, "title": shown_title(e), "fields": {**(e.get("fields") or {}), **({} if date else own_titles(e))}}
    start, end, utc, utc_end, zone, end_zone = moments(e)
    rule = e.get("rule")
    meeting = bool(e.get("org") or e.get("att"))
    p = shared(e, "IPM.Appointment")
    if e.get("title"):
        p["0x0070"] = e["title"]
    recipients, shown = people(e)
    p.update(shown)
    if e.get("org"):
        name, mail = e["org"].get("name") or e["org"]["mail"], e["org"]["mail"]
        p.update({"0x0042": name, "0x0C1A": name})
        if mail:
            p.update({"0x0064": "SMTP", "0x0065": mail, "0x0041": one_off(name, mail)})
            p.update({"0x0C1E": "SMTP", "0x0C1F": mail, "0x0C19": one_off(name, mail)})
    # "answer": what the user said to somebody else's meeting, 0 for a meeting that the user is no guest of.
    answer = e.get("answer")
    invited = dict(e.get("x", [])).get("X-MOZ-RECEIVED-DTSTAMP")
    if answer is None or invited:
        p["0x0039"] = p["0x0E06"] = p["0x3007"] if answer is None else ft(clock(invited.rstrip("Z")))
    else:
        p["0x0039"] = p["0x0E06"] = Maybe(lambda found: "expected nothing: the time of the invitation is not known")
    if answer is None and any(a.get("part") in ANSWERS for a in e.get("att", []) if a["mail"] != (e.get("org") or {}).get("mail")):
        p[APPOINTMENT(0x8229)] = True
    if answer == 0:
        p[APPOINTMENT(0x8207)] = 9
    p.update({
        "0x1080": (0x402 if meeting else 0x400) + bool(rule), APPOINTMENT(0x8205): 0 if e.get("transp") == "TRANSPARENT" else 1 if e.get("status") == "TENTATIVE" else 2,
        APPOINTMENT(0x820D): ft(utc), APPOINTMENT(0x820E): ft(utc_end), APPOINTMENT(0x8215): bool(e.get("allday")), APPOINTMENT(0x8223): bool(rule), APPOINTMENT(0x8241): 0,
        APPOINTMENT(0x8234): zone_text(zone), APPOINTMENT(0x825E): zoned(zone, 2, start.year), APPOINTMENT(0x825F): zoned(end_zone, 2, start.year),
        COMMON(0x8510): 369, COMMON(0x8516): ft(utc), COMMON(0x8517): ft(utc_end)})
    if e.get("loc"):
        p[APPOINTMENT(0x8208)] = e["loc"]
    if meeting or e.get("status") == "CANCELLED":
        p[APPOINTMENT(0x8217)] = ((1 if answer is None else 3) if meeting else 0) | (4 if e.get("status") == "CANCELLED" else 0)
        p[APPOINTMENT(0x8218)] = Maybe(0) if not meeting else 1 if answer is None else answer
    attachments = attached(e)
    minutes = reminder(e, utc, utc_end)
    first = utc
    if rule:
        dates, blob = series(source)
        # 2.2.1.14 and 2.2.1.15: midnight of this computer, on the days of the series. Outlook 16 did so for New York and Santiago, and with 23:59 for no end.
        clip = local_midnight(clock(e["start"][:8]))
        p.update({APPOINTMENT(0x8213): round((end - start) / MINUTE), APPOINTMENT(0x8216): blob, APPOINTMENT(0x8233): zone_struct(zone, start.year),
                  APPOINTMENT(0x8260): zoned(zone, 3, start.year), APPOINTMENT(0x8235): ft(clip),
                  APPOINTMENT(0x8231): Maybe({"DAILY": 1, "WEEKLY": 2, "MONTHLY": 3, "YEARLY": 4}[rule["freq"]]),
                  APPOINTMENT(0x8236): instead(ft(local_midnight(midnight(dates[-1]))), ft(local_midnight(until_day(rule["until"], zone))), "the day of UNTIL, expected the last date")
                  if rule.get("until") else ft(local_midnight(midnight(dates[-1])) if rule.get("count") else local_midnight(FOREVER) + 1439 * MINUTE)})
        attachments += [exception(source, c) for c in e.get("changed", [])]
        if any("att" in c for c in e.get("changed", [])):
            p[APPOINTMENT(0x822B)] = True
        left = [recur.to_utc(d, zone) for d in dates if d not in map(clock, e.get("deleted", []))]
        today = datetime.datetime.now(datetime.timezone.utc).replace(tzinfo=None)
        if minutes is not None:
            # Outlook 16: the signal of its own series is that of the next date, the time stays that of the first one.
            first = next((d for d in left if d - minutes * MINUTE > today), utc)
    else:
        p.update({APPOINTMENT(0x8235): ft(utc), APPOINTMENT(0x8236): ft(utc_end)})
    if minutes is None or first is None:
        p[COMMON(0x8503)] = False
    else:
        p.update(reminding(utc, first - minutes * MINUTE, minutes))
    p.update(e.get("expect", {}))
    return {"title": e.get("title"), "at": APPOINTMENT(0x820D), "folder": folder, "props": {k: v for k, v in p.items() if v is not ...}, "recipients": recipients,
            "attachments": attachments}


def exception(e, c):
    """A changed date is an item inside the series (MS-OXOCAL 2.2.10)."""
    item = instance(e, c)
    start, end, utc, utc_end, zone, end_zone = moments(item)
    original = recur.to_utc(clock(c["day"]), moments(e)[4])
    whole = event({k: v for k, v in item.items() if k != "expect"}, date=True)
    p = whole["props"]
    for key in ("0x1080", "0x0E17"):
        p.pop(key)
    # The reminder of a changed date follows from its start and the minutes.
    for key in [k for k in (COMMON(0x8502), COMMON(0x8560)) if k in p]:
        p[key] = Maybe(p[key])
    p.setdefault(COMMON(0x8502), Maybe(ft(utc)))
    if "desc" in c or "html" in c:
        p[APPOINTMENT(0x8206)] = True
    p.update({"0x001A": "IPM.OLE.CLASS.{00061055-0000-0000-C000-000000000046}", "0x0060": ft(utc),
              "0x0061": ft(utc_end), APPOINTMENT(0x8228): ft(original),
              APPOINTMENT(0x8223): True, APPOINTMENT(0x8213): Maybe(round((utc_end - utc) / MINUTE)), APPOINTMENT(0x8214): Maybe(0), "0x0002": Maybe(True)})
    if item.get("allday") and not e.get("allday"):
        # Outlook's own series: midnight in the zone of the series, and the calendar has that of this computer.
        there = moments(e)[4]
        begin, over = recur.to_utc(start, there), recur.to_utc(end, there)
        p.update({APPOINTMENT(0x820D): ft(begin), APPOINTMENT(0x820E): ft(over), APPOINTMENT(0x8213): round((over - begin) / DAY) * 1440,       # also when the clock changes
                  APPOINTMENT(0x8234): zone_text(there), APPOINTMENT(0x825E): zoned(there, 2, start.year), APPOINTMENT(0x825F): zoned(there, 2, start.year)})
    if "status" in c and e.get("status") == "CANCELLED":
        p.setdefault(APPOINTMENT(0x8217), 0)      # it takes place in a series that does not
    p.update(c.get("expect", {}))
    # A date holds people and files only when they are others than those of the series, MS-OXOCAL 2.2.4.10.1 for the flags.
    who = lambda r: r["0x3003"] or r["0x3001"]
    mine = {who(r["props"]): r["props"] for r in people(e)[0]}
    whole["recipients"] = whole["recipients"] if "att" in c else []
    for r in whole["recipients"]:
        r = r["props"]
        if who(r) in mine and r["0x5FFF"] != mine[who(r)]["0x5FFF"]:
            r["0x5FFD"] |= 0x10
    if "att" in c:
        here = {who(r["props"]) for r in whole["recipients"]}
        whole["recipients"] += [{"props": {**r, "0x5FFD": r["0x5FFD"] | 0x20}} for mail, r in mine.items() if mail not in here]
    if item.get("answer") and ("answer" in c or "status" in c):
        p[APPOINTMENT(0x8207)] = Maybe(0)     # the series can have another value
    if "files" not in c:
        whole["attachments"], p["0x0E07"] = [], 1
    outer = {"0x3001": "Untitled", "0x3705": 5, "0x370B": -1, "0x3714": 0, "0x7FF9": ft(original), "0x7FFA": 0, "0x7FFB": ft(start), "0x7FFC": ft(end), "0x7FFD": 2,
             "0x7FFE": True, "0x7FFF": False, "0x3702": None, "0x3701": lambda found: None if set(found) == {"object"} else "not an item"}
    return {"props": outer, "message": {**whole, "folder": None, "props": {k: v for k, v in p.items() if v is not ...}}}


def minutes_of(moment):
    return round((moment - recur.ZERO) / MINUTE)


def midnight(moment):
    return datetime.datetime(moment.year, moment.month, moment.day)


def until_day(until, zone):
    """The day of UNTIL in the zone of the series."""
    moment = clock(until.rstrip("Z"))
    if until.endswith("Z") and zone not in ("UTC", "floating"):
        moment = moment.replace(tzinfo=datetime.timezone.utc).astimezone(zoneinfo.ZoneInfo(zone))
    return midnight(moment)


BITS = {"SU": 1, "MO": 2, "TU": 4, "WE": 8, "TH": 16, "FR": 32, "SA": 64}


def pattern(rule, start, dates):
    """The RecurrencePattern that a rule asks for (MS-OXOCAL 2.2.1.44.1)."""
    every, day = rule.get("interval", 1), midnight(start)
    p = {"freq": {"DAILY": 0x200A, "WEEKLY": 0x200B, "MONTHLY": 0x200C, "YEARLY": 0x200D}[rule["freq"]], "calendar": 0, "sliding": 0}
    months = every * (12 if rule["freq"] == "YEARLY" else 1)
    if rule["freq"] == "WEEKLY":
        p.update(type=1, period=every, mask=sum(BITS[d] for d in rule.get("byday") or [recur.WEEKDAYS[day.weekday()]]))
    elif rule["freq"] == "DAILY":
        p.update(type=0, period=every * 1440, first=minutes_of(day) % (every * 1440))
    else:
        since = ((day.year - 1601) * 12 + day.month - 1) % months
        p.update(period=months, first=minutes_of(datetime.datetime(1601 + since // 12, since % 12 + 1, 1)))
        if rule.get("byday"):
            nth = int(rule["byday"][0][:-2])
            p.update(type=3, mask=BITS[rule["byday"][0][-2:]], nth=5 if nth == -1 else nth)
        else:
            number = (rule.get("bymonthday") or [day.day])[0]
            p.update(type=2, day=31 if number == -1 else number)
    ends = rule.get("count") or rule.get("until")
    p.update(end=0x2022 if rule.get("count") else 0x2021 if rule.get("until") else 0x2023, count=len(dates) if ends else 10, start=day, last=midnight(dates[-1]) if ends else None)
    return p


def differs(wanted, p):
    """The first day of the week is free where the dates stay the same, which is checked apart. The first week must fit it."""
    wrong = [f"{k}: expected {wanted[k]}, found {p.get(k)}" for k in wanted if wanted[k] != p.get(k)]
    if p["type"] == 1:
        week = p["start"] - ((p["start"].weekday() + 1 - p["weekstart"]) % 7) * DAY
        if p["first"] != minutes_of(week) % (p["period"] * 10080):
            wrong.append(f"first: found {p['first']}, the week begins on {week}")
    return wrong


def series(e):
    """(all dates of the rule, the check of AppointmentRecurrencePattern)"""
    start, end, _, _, zone, _ = moments(e)
    dates = recur.expand(e["rule"], start, pimgen.HORIZON, zone)
    changes = [(clock(c["day"]), c, instance(e, c)) for c in e.get("changed", [])]
    wanted = {**pattern(e["rule"], start, dates), "deleted": sorted(midnight(d) for d in [*map(clock, e.get("deleted", [])), *(day for day, _, _ in changes)]),
              "modified": sorted(midnight(clock(i["start"])) for _, _, i in changes), "from": start.hour * 60 + start.minute}
    wanted["to"] = wanted["from"] + round((end - start) / MINUTE)
    if e["rule"]["freq"] == "YEARLY" and (start.month, start.day) == (2, 29) and not e["rule"].keys() & {"count", "until"}:
        # 2100 is no leap year. RFC 5545 3.3.10 has no date then, and Outlook would show the 28th. The converter looks as far as the year 4000.
        wanted["deleted"] += [datetime.datetime(y, 2, 28) for y in range(start.year, 4000, e["rule"].get("interval", 1)) if not calendar.isleap(y)]
    exceptions = []
    for day, c, i in sorted(changes, key=lambda x: x[2]["start"]):
        x = {"start": clock(i["start"]), "end": clock(i["end"]), "original": day}
        if shown_title(i) != shown_title(e):
            x["subject"] = shown_title(i)
        if "loc" in c:
            x["location"] = c["loc"]
        if "transp" in c or c.get("status") == "TENTATIVE":
            x["busy"] = 0 if i.get("transp") == "TRANSPARENT" else 1 if i.get("status") == "TENTATIVE" else 2
        if "allday" in c:
            x["allday"] = int(c["allday"])
        if "status" in c and (c["status"] == "CANCELLED") != (e.get("status") == "CANCELLED") or c.get("att") and not e.get("att"):
            x["meeting"] = event({k: v for k, v in i.items() if k != "expect"})["props"].get(APPOINTMENT(0x8217), 0)     # the same in both places, 2.2.1.44.2
        if "alarms" in c:
            s = recur.to_utc(clock(i["start"]), zone)
            minutes = reminder(i, s, recur.to_utc(clock(i["end"]), zone))
            if (minutes is None) != (not e.get("alarms")):
                x["reminder"] = int(minutes is not None)
            if minutes is not None:
                x["delta"] = minutes
        if "desc" in c or "html" in c:
            x["body"] = True
        if "files" in c or i.get("links"):
            x["attachment"] = int(bool(i.get("files") or i.get("links")))
        exceptions.append(x)

    def check(found):
        p = read_appointment(raw(found))
        wrong = differs(wanted, p)
        if p["exceptions"] != exceptions:
            wrong.append(f"changed dates: expected {exceptions}, found {p['exceptions']}")
        # The same once more by another way: the dates that a calendar shows.
        gone = {*map(clock, e.get("deleted", [])), *(day for day, _, _ in changes)}
        mine = sorted([(d, d + (end - start)) for d in dates if d not in gone] + [(x["start"], x["end"]) for x in exceptions])
        theirs = [(a, b) for a, b, _ in recur.pattern_dates(recur.read_pattern(raw(found)), pimgen.HORIZON)]
        if [m for m in mine if m[0] <= pimgen.HORIZON] != theirs:
            wrong.append("the dates differ")
        return "; ".join(wrong) or None
    return dates, check


def read_appointment(data):
    """AppointmentRecurrencePattern to its last byte, with what recur.read_pattern leaves out."""
    p = recur.read_pattern(data)
    b = Reader(data)
    b.at = 22 + {0: 0, 1: 4, 2: 4, 3: 8, 4: 4}[p["type"]] + 12
    b.dates(), b.dates()
    b.bytes(8)
    if b.take("II") != (0x3006, 0x3009):
        raise ValueError("wrong version of the second part")
    b.bytes(8)
    out, marks = [], []
    for _ in range(b.take("H")):
        x = {"start": b.date(), "end": b.date(), "original": b.date()}
        flags = b.take("H")
        if flags & ~0x3FF:
            raise ValueError(f"unknown marks {flags:x}")
        for bit, name in ((1, "subject"), (2, "meeting"), (4, "delta"), (8, "reminder"), (0x10, "location"), (0x20, "busy"), (0x40, "attachment"), (0x80, "allday"), (0x100, "colour")):
            if flags & bit and name in ("subject", "location"):
                longer, size = b.take("HH")
                if longer != size + 1:
                    raise ValueError("wrong length of a text")
                x[name] = b.bytes(size)
            elif flags & bit:
                x[name] = b.take("I")
        if flags & 0x200:
            x["body"] = True
        out.append(x)
        marks.append(flags)
    b.bytes(b.take("I"))
    for x, flags in zip(out, marks):
        b.bytes(b.take("I"))                                # ChangeHighlight, all of it optional
        b.bytes(b.take("I"))
        if flags & 0x11:
            if (b.date(), b.date(), b.date()) != (x["start"], x["end"], x["original"]):
                raise ValueError("the times of a changed date differ in the two places")
            for bit, name in ((1, "subject"), (0x10, "location")):
                if flags & bit:
                    wide = b.text(b.take("H"))
                    if len(wide.encode("utf-16-le")) // 2 != len(x[name]) or any(chr(n) != w for n, w in zip(x[name], wide) if n < 128 and n != 63 and w < "\x80"):
                        raise ValueError("the two copies of a text differ")
                    x[name] = wide
            b.bytes(b.take("I"))
    b.bytes(b.take("I"))
    b.ended()
    return {**p, "exceptions": out}


# --- Tasks ----------------------------------------------------------------------------------------

def is_here(zone):
    """Whether the clock of this computer is that of the zone, in winter and in summer."""
    days = (datetime.datetime(2026, month, 15, 12) for month in (1, 7))
    return all(pimgen.here(d) == d.replace(tzinfo=datetime.timezone.utc).astimezone(zoneinfo.ZoneInfo(zone)).replace(tzinfo=None) for d in days)


def task(t, folder=None):
    """MS-OXOTASK 2.2.2. Outlook knows only days. The clock time goes into a field of its own."""
    zone = t.get("tz", "UTC")
    done = bool(t.get("done") or t.get("percent") == 100 or t.get("status") == "COMPLETED")
    percent = 100 if done else t.get("percent", 0)
    utc = {k: recur.to_utc(clock(t[k]), zone) for k in ("start", "due") if t.get(k)}
    p = shared({**t, "fields": None}, "IPM.Task")
    status = 2 if done else 1 if percent or t.get("status") == "IN-PROCESS" else 0
    p.update({TASK(0x8101): status, TASK(0x8102): percent / 100, TASK(0x811C): done, TASK(0x8126): True if t.get("rule") else Maybe(False), TASK(0x8129): 0, COMMON(0x8518): 0})
    own = dict(t.get("fields") or {})
    for key, day, plain, name in (("start", 0x8104, 0x8516, "Start time"), ("due", 0x8105, 0x8517, "Due time")):
        if key in utc:
            here = pimgen.here(utc[key])
            p.update({TASK(day): ft(midnight(here)), COMMON(plain): ft(recur.to_utc(midnight(here), "floating"))})
            if zone != "floating" or here != midnight(here):
                own[name] = f"{here:%Y-%m-%d %H:%M}"
                if zone == "floating" or not is_here(zone):    # without it the later dates of a series would not be known
                    own[name + " zone"] = zone
    if t.get("done") and (here := pimgen.here(clock(t["done"]))) != midnight(here):
        own["Completed time"] = f"{here:%Y-%m-%d %H:%M}"
    p.update(fields(own))
    if done and t.get("done"):
        p[TASK(0x810F)] = ft(recur.to_utc(midnight(pimgen.here(clock(t["done"]))), "floating"))     # 2.2.2.2.9
    if t.get("rule"):
        start = midnight(pimgen.here(utc["start"]))
        dates = recur.expand(t["rule"], start, pimgen.HORIZON)
        wanted = {**pattern(t["rule"], start, dates), "deleted": [], "modified": []}

        def check(found):
            seen = recur.read_pattern(raw(found))
            size = 22 + {0: 0, 1: 4, 2: 4, 3: 8, 4: 4}[seen["type"]] + 28
            theirs = [a for a, _, _ in recur.pattern_dates({**seen, "from": 0, "to": 0}, pimgen.HORIZON)]
            return "; ".join(differs(wanted, seen) + ([] if theirs == dates else ["the dates differ"])
                             + ([] if size == len(raw(found)) else [f"{len(raw(found))} bytes, expected {size}"])) or None
        p.update({TASK(0x8116): check, TASK(0x8109): False})                                          # 2.2.2.2.15
    if t.get("alarms") and not done:
        a = t["alarms"][0]
        at = clock(a["abs"].rstrip("Z")) if "abs" in a else (utc.get("due") if a.get("end") or "start" not in utc else utc["start"]) + datetime.timedelta(seconds=a["s"])
        p.update({COMMON(0x8501): 0, COMMON(0x8502): ft(at), COMMON(0x8503): True, COMMON(0x8560): ft(at)})
    else:
        p[COMMON(0x8503)] = False
    # As in a task that Outlook 16 made. ScanPST cannot give an item without the topic a row in its folder.
    p["0x0070"], p["0x1080"] = t["title"] or ..., 0x501 if t.get("rule") else 0x500
    p.update(t.get("expect", {}))
    return {"title": t["title"], "folder": folder, "props": {k: v for k, v in p.items() if v is not ...}, "attachments": attached(t)}


# --- Contacts -------------------------------------------------------------------------------------

def write_book(path, book):
    """pimgen writes the tables. The vCard is the one of the case, line by line."""
    cards = [{k: c[k] for k in ("id", "modified", "mails", "lines") if k in c} for c in book["cards"]]
    pimgen.write_book(path, {**book, "cards": cards})
    db = pimgen.connect(path)
    for c in cards:
        db.execute("UPDATE properties SET value=? WHERE card=? AND name='_vCard'", ("\r\n".join(["BEGIN:VCARD", "VERSION:4.0", *c["lines"], "UID:" + c["id"], "END:VCARD"]) + "\r\n", c["id"]))
    db.commit()
    db.close()


def contact(c, folder=None):
    """The case names the fields by hand, from MS-OXOCNTC 2.2.1. What follows from them is made here."""
    p = {"0x001A": "IPM.Contact", "0x0017": 1, "0x0026": 0, "0x0E07": 0x11 if c.get("photo") else 1, "0x0E17": 0, "0x1080": 0x200, "0x3FDE": 65001, "0x3007": now,         # the source has none
         "0x3008": pimgen.mailgen.filetime(c["modified"])}
    if c.get("name"):
        p.update({"0x0037": c["name"], "0x3001": c["name"], CONTACT(0x8005): c["name"], CONTACT(0x8006): -1})
    for i, mail in enumerate(c.get("mails", [])[:3]):
        block = 0x8080 + 0x10 * i
        p.update({CONTACT(block): mail, CONTACT(block + 2): "SMTP", CONTACT(block + 3): mail, CONTACT(block + 4): mail, CONTACT(block + 5): one_off(mail, mail)})
    if count := min(3, len(c.get("mails", []))):
        p.update({CONTACT(0x8028): list(range(count)), CONTACT(0x8029): (1 << count) - 1})
    for key, tag, plain in (("birthday", "0x3A42", 0x80DE), ("anniversary", "0x3A41", 0x80DF)):
        if c.get(key):
            p.update({tag: ft(local_midnight(clock(c[key]))), CONTACT(plain): ft(clock(c[key]))})
    p.update(fields(c.get("fields")))
    p[PUBLIC + "ContinuMailUid"] = c["id"]           # for the way back to Thunderbird
    p.update(c["props"])
    if "0x0037" in p:
        p["0x0070"] = p["0x0037"]           # as in a contact that Outlook 16 made
    attachments = []
    if c.get("photo"):
        data, extension, kind = c["photo"]
        name = "ContactPicture" + extension
        p[CONTACT(0x8015)] = True
        attachments = [{"props": {"0x3001": name, "0x3701": digest(data), "0x3703": extension, "0x3704": name, "0x3705": 1, "0x3707": name, "0x370B": -1, "0x370E": kind, "0x7FFE": False, "0x7FFF": True}}]
    return {"title": c.get("title") or c["name"], "folder": folder, "props": p, "attachments": attachments}


def written(*parts):
    """A whole address in one text. The documents do not say how to put it together, so only its parts are compared."""
    def check(found):
        rest = found
        for part in parts:
            if part not in rest:
                return f"{part!r} is not in {found!r}"
            rest = rest.replace(part, "", 1)
        return None if not rest.strip() else f"{rest!r} should not be in {found!r}"
    return check


def group(g, book, dump, folder=None):
    """MS-OXOCNTC 2.2.2. A member is the contact in the PST, or an address without one."""
    cards = {c["id"]: c for c in book["cards"]}
    members = [cards[m] for m in g["members"]]
    nodes = {m["node"]: m for m in dump["messages"]}
    store = raw(dump["store"]["0x0FF9"])

    def entries(found):
        seen = []
        for value in found:
            b = Reader(raw(value))
            if b.bytes(20).hex() != "00000000c091add3519dcf11a4a900aa0047faa4" or b.take("B") != 0xC3 or b.bytes(4) != bytes(4) or b.bytes(16) != store:
                return "a member is not a contact of this PST"
            seen.append(nodes[b.take("I")]["props"].get("0x3001"))
            b.ended()
        return same([m["name"] for m in members], seen)

    def checksum(found):
        value = 0xFFFFFFFF
        for entry in item["props"][CONTACT(0x8055)]:
            value = zlib.crc32(raw(entry), value)
        return same(value ^ 0xFFFFFFFF, found & 0xFFFFFFFF)         # zlib turns the bits around at both ends
    item = next((m for m in dump["messages"] if m["props"].get("0x0037") == g["name"] and m["class"] == "IPM.DistList"), None)
    p = {"0x3007": now, "0x3008": now, "0x001A": "IPM.DistList", "0x0017": 1, "0x0026": 0, "0x0037": g["name"], "0x0070": g["name"], "0x3001": g["name"], "0x0E07": 1, "0x0E17": 0, "0x1080": 0x202, "0x3FDE": 65001,
         CONTACT(0x8005): g["name"], CONTACT(0x8006): -1, CONTACT(0x8053): g["name"]}
    if g.get("desc"):
        p["0x1000"] = g["desc"]
    if members:
        p.update({CONTACT(0x8055): entries, CONTACT(0x8054): lambda found: same([(m["name"], "SMTP", (m.get("mails") or [""])[0]) for m in members], [read_one_off(raw(v)) for v in found]),
                  CONTACT(0x804C): checksum})
    p.update(fields(g.get("fields")))
    p[PUBLIC + "ContinuMailUid"] = g["id"]
    return {"title": g["name"], "folder": folder, "props": p}


# --- Saved searches -------------------------------------------------------------------------------

def restriction(b):
    """MS-OXCDATA 2.12, as MS-OXOSRCH 2.2.1.2.8.2 stores it"""
    kind = b.take("I")
    if kind in (0, 1):
        return ["and" if kind == 0 else "or", *(restriction(b) for _ in range(b.take("I")))]
    if kind == 2:
        return ["not", restriction(b)]
    if kind == 3:
        fuzzy, tag = b.take("II")
        return ["content", fuzzy, tag, value(b)]
    if kind == 4:
        operator, tag = b.take("II")
        return ["property", operator, tag, value(b)]
    if kind == 6:
        return ["bits", *b.take("III")]
    if kind == 8:
        return ["exists", b.take("I")]
    raise ValueError(f"restriction {kind}")


def tree_of(found):
    """Only the restriction of a definition. search() checks the rest."""
    b = Reader(raw(found))
    b.take("IIIBIIB")
    b.bytes(b.take("I"))
    b.take("I")
    return restriction(b)


def value(b):
    tag = b.take("I")
    kind = tag & 0xFFFF
    if kind == 3:
        return [tag, b.take("i")]
    if kind == 0x1F:
        # The documents do not say that the size stands before a text. Outlook 16 writes it so, says OutlookSearch.cs.
        text = b.text(b.take("H") // 2)
        if not text.endswith("\0"):
            raise ValueError("a text without an end")
        return [tag, text[:-1]]
    raise ValueError(f"value of type {kind:x}")


def search(s, dump):
    """The item of a search folder (MS-OXOSRCH 2.2.1)."""
    nodes = {f["node"]: f["path"] for f in dump["folders"]}
    store = raw(dump["store"]["0x0FF9"])

    def definition(found):
        b = Reader(raw(found))
        if (b.take("I"), b.take("I"), b.take("I"), b.take("B")) != (0x1004, 0x48, 0, 0):
            return "wrong start"
        if b.take("I") != 0:
            return "bytes to skip"
        deep = b.take("I")
        if b.take("B"):
            return "a list of names"
        size = b.take("I")
        lists = Reader(b.bytes(size))
        count, _ = lists.take("II")
        sizes = [lists.take("II")[0] for _ in range(count)]
        folders = []
        for one in sizes:
            entry = Reader(lists.bytes(one))
            if entry.take("I") or entry.bytes(16) != store:
                return "a folder of another file"
            folders.append(nodes.get(entry.take("I")))
            entry.ended()
            lists.bytes(-one % 4)
        lists.ended()
        if b.take("I") != 0:
            return "bytes to skip"
        tree = restriction(b)
        if b.take("I") != 0:
            return "bytes to skip"
        b.ended()
        return same((0, sorted(s["folders"]), s["tree"](dump) if callable(s["tree"]) else s["tree"]), (deep, sorted(folders), tree))
    minute = time.time() / 60 + 194074560

    made = next((i["props"] for i in dump["searchItems"] if i["props"].get("0x0037") == s["name"]), {})

    def moment(other):
        """2.2.1.2.4 and 2.2.1.2.5: last used now, and to be filled at once. So both are the same minute."""
        return lambda found: None if abs(found - minute) < 60 and found == other else f"{found} is not the time of the conversion"
    p = {"0x6834": moment(made.get("0x683A")), "0x683A": moment(made.get("0x6834")), "0x6847": lambda found: None if found else "no mark",
         "0x3007": now, "0x3008": now, "0x001A": "IPM.Microsoft.WunderBar.SFInfo", "0x0037": s["name"], "0x3001": s["name"], "0x0E07": 0x40, "0x0E17": 0, "0x6841": 1, "0x6845": definition, "0x6846": 0x48,
         "0x6842": lambda found: same(16, found["size"]), "0x6848": 0}
    return {"title": s["name"], "props": p}


# --- Run ------------------------------------------------------------------------------------------

ACCOUNT = {"id": "account1", "type": "none", "host": "Local Folders"}


def write_profile(kind, cases, root):
    folders = [{"path": path, "mails": []} for path in cases.get("folders", [["Alpha"]])]
    searches = [{**s, "account": "account1", "scope": [["account1", path[1:]] for path in s["folders"]]} for s in cases.get("searches", [])]
    tbprofile.write({"accounts": [{**ACCOUNT, "folders": folders}], "searches": searches, "tags": cases.get("tags", [])}, root)
    prefs = []
    if kind in ("calendar", "tasks"):
        store = Store(root / "calendar-data" / "local.sqlite")
        for e in cases.get("events", []):
            store.event("c1", e)
        for t in cases.get("tasks", []):
            store.task("c1", t)
            store.html("c1", t, None, None)
        store.close()
        prefs = [f'user_pref("calendar.registry.c1.{k}", "{v}");' for k, v in (("name", "Work"), ("type", "storage"), ("uri", "moz-storage-calendar://"))]
        if cases.get("me"):
            prefs.append(f'user_pref("mail.identity.id1.useremail", "{cases["me"]}");')
    if kind == "contacts":
        write_book(root / "abook.sqlite", cases)
        prefs = ['user_pref("ldap_2.servers.pab.filename", "abook.sqlite");']
    with open(root / "prefs.js", "a", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(prefs) + "\n")


def parts(e):
    """The items that Outlook needs for one event of the source. None takes a value away."""
    items = [{k: v for k, v in {**e, "rdates": None, **part}.items() if v is not None} for part in e.get("parts", [{}])]
    if e.get("parts") and sorted(d for i in items for d in shown(i)) != sorted(shown(e)):
        raise AssertionError(f"the parts of {e['title']!r} have other dates than the event")
    return items


def shown(e):
    """The dates in a calendar, by the source alone."""
    start = clock(e["start"])
    dates = set(recur.expand(e["rule"], start, pimgen.HORIZON, moments(e)[4]) if e.get("rule") else [start]) | {clock(d) for d in e.get("rdates") or []}
    return (dates - {clock(d) for d in e.get("deleted") or []} - {clock(c["day"]) for c in e.get("changed") or []}) | {clock(c.get("start", c["day"])) for c in e.get("changed") or []}


def expected_items(kind, cases, dump):
    if kind == "calendar":
        return [event(x, ["Calendars", "Work"]) for e in cases["events"] for x in parts(e)]
    if kind == "tasks":
        return [task(t, ["Tasks", "Work"]) for t in cases["tasks"]]
    if kind == "contacts":
        book = ["Contacts", "Personal Address Book"]
        return [contact(c, book) for c in cases["cards"]] + [group(g, cases, dump, book) for g in cases["lists"]]
    return [search(s, dump) for s in cases["searches"] if s.get("tree")]


def notes(cases, dump):
    """The hidden notes with every search as Thunderbird has it, which an export goes by. Their form is the converter's own."""
    nodes, found = {f["node"]: f["path"] for f in dump["folders"]}, []
    for item in dump["associatedMessages"]:
        if item["class"] != "IPM.Configuration.ContinuMailSavedSearch":
            found.append(("", item["class"]))
            continue
        note = json.loads(raw(item["props"]["0x7C08"]))
        found.append((note["name"], note["terms"], note["online"], nodes.get(note["parent"]), sorted(nodes.get(s["folder"]) for s in note["scope"]), note["native"] is not None))
    wanted = [(s["name"], s["terms"], False, ["Local Folders"], sorted(s["folders"]), s.get("tree") is not None) for s in cases["searches"]]
    return [(n[0], "note", f"missing or wrong: {n}") for n in wanted if n not in found] + [(n[0], "note", f"not expected: {n}") for n in found if n not in wanted]


def judge(kind, cases, dump):
    """[(item, key, what is wrong)]"""
    wrong = [("PST", "errors", str(dump["errors"]))] if dump["errors"] or dump["unverified"] else []
    left = list(dump["searchItems"] if kind == "searches" else dump["messages"])
    for one in expected_items(kind, cases, dump):
        found = [m for m in left if subject(m["props"].get("0x0037")) == one["title"]]
        if one.get("at"):
            found = sorted(found, key=lambda m: m["props"].get(one["at"]) != one["props"][one["at"]])
        if not found:
            wrong.append((one["title"], "item", "missing"))
            continue
        left.remove(found[0])
        wrong += [(one["title"], key, why) for key, why in compare_item(one, found[0])]
    wrong += [(subject(m["props"].get("0x0037")), "item", f"not expected: {m['class']} in {m['folder']}") for m in left]
    if kind == "searches":
        wrong += notes(cases, dump)
    else:
        classes = {"calendar": "IPF.Appointment", "tasks": "IPF.Task", "contacts": "IPF.Contact"}
        place = expected_items(kind, cases, dump)[0]["folder"]
        folder = next((f["props"] for f in dump["folders"] if f["path"] == place), {})
        wrong += [("folder", key, why) for key, want in (("0x3613", classes[kind]), ("0x3602", len(expected_items(kind, cases, dump))), ("0x3603", 0))
                  if (why := same(want, folder.get(key)))]
    return wrong


def returned(searches, folder):
    """The searches of the exported profile against the source."""
    import pipeline
    wrong, found = [], {}
    for msf in (folder.rglob("*.msf") if folder else []):
        text = msf.read_bytes().decode("latin-1")
        if pipeline.index_value(text, "searchFolderUri"):
            found[pipeline.index_value(text, "folderName") or msf.stem] = [pipeline.index_value(text, "searchStr"), pipeline.index_value(text, "searchFolderUri"),
                                                                       pipeline.index_value(text, "searchOnline")]
    prefs = (folder / "prefs.js").read_text("utf-8") if folder else ""
    names = {key: json.loads(name) for key, name in re.findall(r'"mailnews\.tags\.([^"]+)\.tag", (".*?")\);', prefs)}
    for s in searches:
        terms, uri, online = found.pop(s["name"], [None, "", None])
        for key in re.findall(r"\(tag,[^,]*,([^)]*)\)", terms or ""):      # a tag has another key in the new profile, but the same name
            terms = terms.replace(f",{key})", f",{names.get(key)})")
        scope = sorted(["Local Folders", *map(tbprofile.urllib.parse.unquote, u.split("/")[4:])] for u in uri.split("|") if u)
        for key, want, have in (("terms", s.get("back", s["terms"]), terms), ("scope", sorted(s["folders"]), scope), ("online", "0", online)):
            if why := same(want, have):
                wrong.append((s["name"], "returned " + key, why))
    return wrong + [(name, "returned", "not expected") for name in found]


def run_kind(kind, cases, runner, work):
    write_profile(kind, cases, work / "profile")
    run, report, psts = runner.convert(work / "convert", profile=work / "profile")
    if len(psts) != 1:
        return [("run", "convert", f"exit {run.code}, {len(psts)} PST: {run.stdout[-500:]} {run.stderr[-500:]}")], 0
    dump, _ = runner.dump(psts[0], work / "read")
    if not dump:
        return [("run", "read", "the reader cannot read the PST")], 0
    wrong = judge(kind, cases, dump)
    if why := same(cases.get("outcome", "complete-with-limitations"), run.final.get("outcome")):
        wrong.append(("run", "outcome", why))
    issues = collections.Counter({i["code"]: i["count"] for i in run.final["issues"]})
    wanted = collections.Counter(cases.get("issues", {}))
    # Outlook has the status and the importance of an event, so the exact word beside them is not worth a note. A title that got the word "Canceled" has a note of its own.
    small = {FIELD + "Status", FIELD + "Priority", FIELD + "Time zone"} if kind == "calendar" else set()
    def noted(one, key):
        name = key.partition(" on 20")[0]
        return name.startswith(FIELD) and name not in small and not (name == FIELD + "Title" and (name != key or (one["title"] or "").startswith("Canceled: ")))
    if own := sum(any(noted(one, k) for k in one["props"]) for one in expected_items(kind, cases, dump)):
        wanted["values-in-user-fields"] = own
    for one in [i for key in ("events", "tasks", "cards", "lists", "searches") for i in cases.get(key, [])]:
        wanted.update(one.get("issues", {}))
    wrong += [("report", code, f"expected {wanted[code]}, found {issues[code]}") for code in sorted({*issues, *wanted}) if issues[code] != wanted[code]]
    if kind == "searches":
        back, folder = runner.export(psts[0], work / "export")
        wrong += [("report", "export " + i["code"], f"not expected, found {i['count']}") for i in back.final["issues"]]
        wrong += returned(cases["searches"], folder)
    return wrong, len(dump["messages"]) + len(dump["searchItems"])


def settle(found, known):
    """(what is new, what is known, what was fixed). A known difference is known word by word, and one that is gone must leave the list."""
    listed = {tuple(d) for fault in known for d in fault["differences"]}
    return [f for f in found if f not in listed], [f for f in found if f in listed], sorted(listed - set(found))


def run_all(cli, validator, work, only=None):
    import pim_cases
    import textsearch
    runner = tools.Tools(cli, validator)
    kinds = {k: v for k, v in pim_cases.KINDS.items() if not only or k in only}
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        jobs = {kind: pool.submit(run_kind, kind, cases, runner, work / kind) for kind, cases in kinds.items()}
        if not only or "text" in only:
            jobs["text"] = pool.submit(textsearch.run, runner, work / "text")
    found, items = [], 0
    for kind, job in jobs.items():
        wrong, count = job.result()
        found += [(kind, *w) for w in wrong]
        items += count
    return found, items


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--cli", required=True)
    parser.add_argument("--validator", required=True)
    parser.add_argument("--kind", action="append")
    parser.add_argument("--keep", type=Path, help="a new folder for all files of the run")
    options = parser.parse_args(arguments)
    sys.stdout.reconfigure(encoding="utf-8")
    began = time.time()
    with tempfile.TemporaryDirectory(prefix="pim-", ignore_cleanup_errors=True) as temp:
        found, items = run_all(options.cli, options.validator, options.keep or Path(temp), options.kind)
    known = json.loads((HERE / "pim_known.json").read_text("utf-8"))
    if options.kind:
        known = [{**k, "differences": [d for d in k["differences"] if d[0] in options.kind]} for k in known]
    new, old, fixed = settle(found, known)
    for kind, item, key, why in new:
        print(f"FAIL {kind} | {item} | {key} | {why}")
    for fault in known:
        if count := sum(tuple(d) in old for d in fault["differences"]):
            print(f"known, {count} times: {fault['fault']}")
    for difference in fixed:
        print(f"FIXED {' | '.join(difference)}: remove it from pim_known.json")
    print(f"{items} items, {len(new)} new differences, {len(old)} known, {len(fixed)} fixed, {time.time() - began:.0f} s")
    return 1 if new or fixed or not items else 0


if __name__ == "__main__":
    sys.exit(main())
