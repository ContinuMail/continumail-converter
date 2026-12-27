# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Dates of a repeated item, from the rule (RFC 5545) and from the bytes in the PST (MS-OXOCAL 2.2.1.44).

Both walk over the calendar day by day and share nothing but Python's own dates.
"""

import calendar
import datetime
import struct
import zoneinfo

DAY = datetime.timedelta(days=1)
WEEKDAYS = ["MO", "TU", "WE", "TH", "FR", "SA", "SU"]
ZERO = datetime.datetime(1601, 1, 1)
EPOCH = datetime.datetime(1970, 1, 1)


def to_utc(local, zone, fold=1):
    """A naive UTC time for the clock time of a zone. "floating" is the zone of this computer.

    Of two equal hours Thunderbird stores the second, and a skipped hour an hour early (162.0, ESR 153.9.0). Outlook is fold=0."""
    if zone == "UTC":
        return local
    if zone == "floating":
        return EPOCH + datetime.timedelta(seconds=local.timestamp())
    return local.replace(tzinfo=zoneinfo.ZoneInfo(zone), fold=fold).astimezone(datetime.timezone.utc).replace(tzinfo=None)


# --- The rule -------------------------------------------------------------------------------------

def rule_text(rule):
    out = [f"FREQ={rule['freq']}"]
    for key, name in (("interval", "INTERVAL"), ("count", "COUNT"), ("until", "UNTIL")):
        if rule.get(key):
            out.append(f"{name}={rule[key]}")
    for key, name in (("byday", "BYDAY"), ("bymonthday", "BYMONTHDAY"), ("bymonth", "BYMONTH")):
        if rule.get(key):
            out.append(f"{name}={','.join(map(str, rule[key]))}")
    return "RRULE:" + ";".join(out)


def fits(rule, day, first):
    """Whether the rule has this day. `first` is the day on which it begins."""
    freq, every = rule["freq"], rule.get("interval", 1)
    byday, bymonthday, bymonth = rule.get("byday"), rule.get("bymonthday"), rule.get("bymonth")
    last = calendar.monthrange(day.year, day.month)[1]
    if freq == "DAILY" and (day - first).days % every:
        return False
    if freq == "WEEKLY":
        monday = first - first.weekday() * DAY
        if (day - monday).days // 7 % every or (not byday and day.weekday() != first.weekday()):
            return False
    if freq == "MONTHLY" and ((day.year - first.year) * 12 + day.month - first.month) % every:
        return False
    if freq == "YEARLY" and ((day.year - first.year) % every or (not bymonth and day.month != first.month)):
        return False
    if bymonth and day.month not in bymonth:
        return False
    if bymonthday and day.day not in [n if n > 0 else last + 1 + n for n in bymonthday]:
        return False
    if byday:
        nth, from_end = (day.day - 1) // 7 + 1, -((last - day.day) // 7 + 1)
        if not any(d[-2:] == WEEKDAYS[day.weekday()] and (d[:-2] in ("", str(nth), "+" + str(nth), str(from_end))) for d in byday):
            return False
    elif freq in ("MONTHLY", "YEARLY") and not bymonthday and day.day != first.day:
        return False
    return True


def expand(rule, start, until, zone="UTC"):
    """Clock times of a rule, up to and with the day `until`. `start` must be the first of them."""
    found, day = [], start
    end = until.date()
    limit = datetime.datetime.strptime(rule["until"], "%Y%m%dT%H%M%SZ") if "T" in rule.get("until", "") else None      # in UTC
    if rule.get("until"):
        end = min(end, datetime.datetime.strptime(rule["until"][:8], "%Y%m%d").date() + (2 * DAY if limit else 0 * DAY))
    while day.date() <= min(end, until.date()) and len(found) < rule.get("count", 1 << 30):
        if fits(rule, datetime.datetime(day.year, day.month, day.day), datetime.datetime(start.year, start.month, start.day)) and (
                limit is None or to_utc(day, zone) <= limit):
            found.append(day)
        day += DAY
    return found


# --- The bytes ------------------------------------------------------------------------------------

class Bytes:
    def __init__(self, data):
        self.data, self.at = data, 0

    def take(self, form):
        values = struct.unpack_from("<" + form, self.data, self.at)
        self.at += struct.calcsize("<" + form)
        return values[0] if len(values) == 1 else values

    def dates(self):
        return [self.date() for _ in range(self.take("I"))]

    def date(self):
        return ZERO + datetime.timedelta(minutes=self.take("I"))


def read_pattern(data):
    """AppointmentRecurrencePattern, or only the RecurrencePattern of a task."""
    b = Bytes(data)
    if b.take("HH") != (0x3004, 0x3004):
        raise ValueError("not a recurrence")
    p = {"freq": b.take("H"), "type": b.take("H"), "calendar": b.take("H"), "first": b.take("I"), "period": b.take("I"), "sliding": b.take("I")}
    if p["type"] == 1:
        p["mask"] = b.take("I")
    elif p["type"] in (2, 4):
        p["day"] = b.take("I")
    elif p["type"] == 3:
        p["mask"], p["nth"] = b.take("II")
    elif p["type"] != 0:
        raise ValueError(f"pattern type {p['type']}")
    p["end"], p["count"], p["weekstart"] = b.take("III")
    p["deleted"], p["modified"] = b.dates(), b.dates()
    p["start"] = b.date()
    last = b.take("I")
    p["last"] = None if last == 0x5AE980DF else ZERO + datetime.timedelta(minutes=last)
    p["exceptions"] = []
    if b.at < len(data):
        b.take("II")
        p["from"], p["to"] = b.take("II")
        for _ in range(b.take("H")):
            x = {"start": b.date(), "end": b.date(), "original": b.date()}
            flags = b.take("H")
            for bit, name in ((1, "subject"), (2, "I"), (4, "delta"), (8, "I"), (16, "location"), (32, "I"), (64, "I"), (128, "I"), (256, "I")):
                if flags & bit and name in ("subject", "location"):
                    b.take("H")
                    size = b.take("H")
                    x[name] = b.data[b.at:b.at + size].decode("cp1252", "replace")
                    b.at += size
                elif flags & bit:
                    x[name] = b.take("I")
            p["exceptions"].append(x)
    return p


def in_pattern(p, day):
    first, last = p["start"], calendar.monthrange(day.year, day.month)[1]
    bit = 1 << (day.weekday() + 1) % 7                     # Sunday is the first bit
    if p["type"] == 0:
        return (day - first).days % (p["period"] // 1440) == 0
    if p["type"] == 1:
        if not p["mask"] & bit:
            return False
        begin = first - ((first.weekday() + 1 - p["weekstart"]) % 7) * DAY
        # A daily rule for weekdays has the period 0 or 1.
        return p["freq"] == 0x200A or (day - begin).days // 7 % max(p["period"], 1) == 0
    if ((day.year - first.year) * 12 + day.month - first.month) % p["period"]:
        return False
    if p["type"] == 2:
        return day.day == min(p["day"], last)
    if p["type"] == 4:
        return day.day == last
    days = [d for d in range(1, last + 1) if p["mask"] & 1 << (datetime.date(day.year, day.month, d).weekday() + 1) % 7]
    return day.day == (days[-1] if p["nth"] == 5 else days[p["nth"] - 1])


def pattern_dates(p, until):
    """[(start, end, changed subject)] on the clock of the series, up to the day `until`."""
    found, day = [], p["start"]
    end = min(p["last"] or until, until)
    gone = {d.date() for d in p["deleted"]}
    while day.date() <= end.date():
        if in_pattern(p, day) and day.date() not in gone:
            found.append((day + datetime.timedelta(minutes=p["from"]), day + datetime.timedelta(minutes=p["to"]), None))
        day += DAY
    return sorted([*found, *((x["start"], x["end"], x.get("subject")) for x in p["exceptions"] if x["start"].date() <= until.date())], key=lambda f: f[:2])


def pattern_count(p):
    """How many dates the pattern itself has, without looking at deleted ones."""
    day, n = p["start"], 0
    while day.date() <= p["last"].date():
        n += in_pattern(p, day)
        day += DAY
    return n


def read_zone(data):
    """TimeZoneDefinition, MS-OXOCAL 2.2.1.41: [(flags, year, bias, standard bias, daylight bias, standard date, daylight date)]"""
    b = Bytes(data)
    b.take("BB")
    b.take("HH")
    size = b.take("H")
    b.at += 2 * size
    rules = []
    for _ in range(b.take("H")):
        b.take("BB")
        b.take("H")
        flags, year = b.take("HH")
        b.at += 14
        bias, standard, daylight = b.take("iii")
        rules.append((flags, year, bias, standard, daylight, b.take("8H"), b.take("8H")))
    return rules


def _change(rule, year):
    """The clock time of a change in a year. A rule names the n-th weekday of a month."""
    fixed, month, weekday, nth, hour, minute, second, _ = rule
    if fixed:
        return datetime.datetime(fixed, month, nth, hour, minute, second) if fixed == year else None
    days = [d for d in range(1, calendar.monthrange(year, month)[1] + 1) if (datetime.date(year, month, d).weekday() + 1) % 7 == weekday]
    return datetime.datetime(year, month, days[min(nth, len(days)) - 1], hour, minute, second)


def zone_utc(rules, local, series=False):
    """The UTC time of a clock time by the rules in the PST."""
    chosen = next((r for r in rules if series and r[0] & 1), None) or next((r for r in rules if not series and r[0] & 2), None)
    older = [r for r in rules if r[1] <= local.year]
    if len(rules) > 1 and not (series and chosen):
        chosen = max(older, key=lambda r: r[1]) if older else min(rules, key=lambda r: r[1])
    chosen = chosen or rules[0]
    _, _, bias, standard, daylight, to_standard, to_daylight = chosen
    extra = standard
    if to_daylight[1]:
        summer, winter = _change(to_daylight, local.year), _change(to_standard, local.year)
        if summer:                      # A time in the hour that is left out has the offset from before it (RFC 5545, 3.3.5).
            summer += datetime.timedelta(minutes=standard - daylight)
        if summer and winter and (summer <= local < winter if summer < winter else not winter <= local < summer):
            extra = daylight
    return local + datetime.timedelta(minutes=bias + extra)
