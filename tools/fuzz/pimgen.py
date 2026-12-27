# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Writes calendars, tasks and contacts as Thunderbird stores them, and states what must be found in the PST."""

import base64
import datetime
import re
import sqlite3
import urllib.parse

import mailgen
import recur

HORIZON = datetime.datetime(2034, 12, 31)       # of the comparison. A rule without an end goes on after it.
TABLES = {
    "cal_events": "cal_id TEXT, id TEXT, time_created INTEGER, last_modified INTEGER, title TEXT, priority INTEGER, privacy TEXT, ical_status TEXT, "
                  "flags INTEGER, event_start INTEGER, event_end INTEGER, event_stamp INTEGER, event_start_tz TEXT, event_end_tz TEXT, "
                  "recurrence_id INTEGER, recurrence_id_tz TEXT, alarm_last_ack INTEGER, offline_journal INTEGER",
    "cal_todos": "cal_id TEXT, id TEXT, time_created INTEGER, last_modified INTEGER, title TEXT, priority INTEGER, privacy TEXT, ical_status TEXT, "
                 "flags INTEGER, todo_entry INTEGER, todo_due INTEGER, todo_completed INTEGER, todo_complete INTEGER, todo_entry_tz TEXT, "
                 "todo_due_tz TEXT, todo_completed_tz TEXT, recurrence_id INTEGER, recurrence_id_tz TEXT, alarm_last_ack INTEGER, "
                 "todo_stamp INTEGER, offline_journal INTEGER",
    "cal_recurrence": "item_id TEXT, cal_id TEXT, icalString TEXT",
    "cal_attendees": "item_id TEXT, recurrence_id INTEGER, recurrence_id_tz TEXT, cal_id TEXT, icalString TEXT",
    "cal_alarms": "cal_id TEXT, item_id TEXT, recurrence_id INTEGER, recurrence_id_tz TEXT, icalString TEXT",
    "cal_attachments": "item_id TEXT, cal_id TEXT, recurrence_id INTEGER, recurrence_id_tz TEXT, icalString TEXT",
    "cal_relations": "cal_id TEXT, item_id TEXT, recurrence_id INTEGER, recurrence_id_tz TEXT, icalString TEXT",
    "cal_properties": "item_id TEXT, key TEXT, value BLOB, recurrence_id INTEGER, recurrence_id_tz TEXT, cal_id TEXT",
    "cal_parameters": "cal_id TEXT, item_id TEXT, recurrence_id INTEGER, recurrence_id_tz TEXT, key1 TEXT, key2 TEXT, value BLOB",
}


def clock(text):
    return datetime.datetime.strptime(text, "%Y%m%dT%H%M%S" if "T" in text else "%Y%m%d")


def micro(utc):
    return round((utc - recur.EPOCH).total_seconds() * 1_000_000)


def stored(local, zone):
    """PRTime as Thunderbird stores it: a floating time is written as if it were UTC."""
    return micro(local if zone == "floating" else recur.to_utc(local, zone))


def ft(utc):
    return mailgen.filetime((utc - recur.EPOCH).total_seconds())


def escape(text):
    return text.replace("\\", "\\\\").replace(";", "\\;").replace(",", "\\,").replace("\n", "\\n")


def quoted(value):
    return f'"{value}"' if re.search(r"[:;,]", value) else value


def picture_link(file):
    """What ties a file to the text: Content-ID, Content-Location, flags, hidden."""
    return ";X-CONTINUMAIL-PICTURE=" + "/".join(urllib.parse.quote(str(v), safe="") for v in file["picture"]) if file.get("picture") else ""


def person(kind, p):
    parts = [kind]
    if p.get("name"):
        parts.append("CN=" + quoted(p["name"]))
    for key, name in (("part", "PARTSTAT"), ("role", "ROLE"), ("type", "CUTYPE")):
        if p.get(key):
            parts.append(f"{name}={p[key]}")
    return ";".join(parts) + ":" + (p["uri"] if p.get("uri") else "mailto:" + p["mail"]) + "\r\n"


def own_fields(own):
    """Fields that somebody made in Outlook, as an export keeps them for Thunderbird. No and 0 are answers too."""
    return "|".join(f"0002032900000000c000000000000046/={name}/{'000B' if isinstance(value, bool) else '0003'}/{base64.b64encode(int(value).to_bytes(4, 'little')).decode()}" for name, value in own.items())


def alarm(a):
    if "abs" in a:
        trigger = "TRIGGER;VALUE=DATE-TIME:" + a["abs"]
    else:
        n = abs(a["s"])
        text = f"P{n // 86400}D" if n and n % 86400 == 0 else f"PT{n // 3600}H" if n and n % 3600 == 0 else f"PT{n // 60}M" if n % 60 == 0 else f"PT{n}S"
        trigger = f"TRIGGER{';RELATED=END' if a.get('end') else ''}:{'-' if a['s'] < 0 else ''}{text}"
    return f"BEGIN:VALARM\r\nACTION:DISPLAY\r\n{trigger}\r\nDESCRIPTION:{escape(a.get('text', 'Default Mozilla Description'))}\r\nEND:VALARM\r\n"


def connect(path):
    """No journal on the disk. A connection that an earlier case left open would delete it from under a new file with the same name."""
    db = sqlite3.connect(path)
    db.execute("PRAGMA journal_mode=MEMORY")
    return db


class Store:
    """calendar-data/local.sqlite"""

    def __init__(self, path):
        path.parent.mkdir(parents=True, exist_ok=True)
        self.db = connect(path)
        for name, columns in TABLES.items():
            self.db.execute(f"CREATE TABLE {name} ({columns})")
        self.db.execute("CREATE TABLE cal_calendar_schema_version (version INTEGER)")
        self.db.execute("INSERT INTO cal_calendar_schema_version VALUES (23)")

    def row(self, table, **values):
        self.db.execute(f"INSERT INTO {table} ({','.join(values)}) VALUES ({','.join('?' * len(values))})", list(values.values()))

    def close(self):
        self.db.commit()
        self.db.close()

    def sides(self, cal, item, rid, rtz):
        at = {"cal_id": cal, "item_id": item["id"], "recurrence_id": rid, "recurrence_id_tz": rtz}
        text = {"DESCRIPTION": item.get("desc"), "LOCATION": item.get("loc"), "TRANSP": item.get("transp"), "URL": item.get("url"),
                "CATEGORIES": ",".join(escape(c) for c in item["cats"]) if item.get("cats") else None,
                "PERCENT-COMPLETE": item.get("percent"), "X-CONTINUMAIL-VALUE": own_fields(item["own"]) if item.get("own") else None, **dict(item.get("x", []))}
        for key, value in text.items():
            if value is not None:
                self.row("cal_properties", key=key, value=str(value), **at)
        for a in item.get("alarms", []):
            self.row("cal_alarms", icalString=alarm(a), **at)
        if item.get("org"):
            self.row("cal_attendees", icalString=person("ORGANIZER", item["org"]), **at)
        for p in item.get("att", []):
            self.row("cal_attendees", icalString=person("ATTENDEE", p), **at)
        for f in item.get("files", []):
            data = base64.b64encode(mailgen.file_bytes(f["data"])).decode()
            self.row("cal_attachments", icalString=f"ATTACH;VALUE=BINARY;ENCODING=BASE64;FMTTYPE=application/octet-stream;FILENAME={quoted(f['name'])}{picture_link(f)}:{data}\r\n", **at)
        for link in item.get("links", []):
            self.row("cal_attachments", icalString=f"ATTACH:{link}\r\n", **at)

    @staticmethod
    def flags(item, rule, changed):
        return ((8 if item.get("allday") else 0) | (2 if item.get("org") or item.get("att") else 0) | 4 | (16 if rule else 0) | (32 if changed else 0)
                | (64 if item.get("files") or item.get("links") else 0) | (256 if item.get("alarms") else 0))

    def recurrence(self, cal, item, zone):
        rule = item.get("rule")
        if not rule:
            return
        self.row("cal_recurrence", item_id=item["id"], cal_id=cal, icalString=recur.rule_text(rule) + "\r\n")
        for day in item.get("deleted", []):
            text = f";VALUE=DATE:{day[:8]}" if item.get("allday") else f":{day}Z" if zone == "UTC" else f":{day}" if zone == "floating" else f";TZID={zone}:{day}"
            self.row("cal_recurrence", item_id=item["id"], cal_id=cal, icalString=f"EXDATE{text}\r\n")

    def event(self, cal, e):
        zone = "floating" if e.get("allday") else e["tz"]

        def write(item, start, end, rid=None):
            self.row("cal_events", cal_id=cal, id=e["id"], time_created=made(e), last_modified=e["modified"] * 10**6, title=item.get("title", ""),
                     priority=item.get("prio"), privacy=item.get("cls"), ical_status=item.get("status"),
                     flags=self.flags(e, e.get("rule") if rid is None else None, e.get("changed") if rid is None else None),
                     event_start=stored(start, zone), event_end=stored(end, zone), event_stamp=e["modified"] * 10**6, event_start_tz=zone, event_end_tz=zone,
                     recurrence_id=rid, recurrence_id_tz=None if rid is None else zone)
            self.sides(cal, item, rid, None if rid is None else zone)
        start, end = clock(e["start"]), clock(e["end"])
        write(e, start, end)
        self.recurrence(cal, e, zone)
        for c in e.get("changed", []):
            write({**e, "title": c.get("title", e["title"])}, clock(c["start"]), clock(c["start"]) + (end - start), stored(clock(c["day"]), zone))

    def task(self, cal, t):
        zone = t.get("tz", "UTC")
        values = {f"todo_{name}": stored(clock(t[key]), zone) for name, key in (("entry", "start"), ("due", "due")) if t.get(key)}
        values.update({f"todo_{name}_tz": zone for name, key in (("entry", "start"), ("due", "due")) if t.get(key)})
        if t.get("done"):
            values.update(todo_completed=micro(clock(t["done"])), todo_completed_tz="UTC")
        self.row("cal_todos", cal_id=cal, id=t["id"], time_created=made(t), last_modified=t["modified"] * 10**6, title=t["title"], priority=t.get("prio"),
                 privacy=t.get("cls"), ical_status=t.get("status"), flags=self.flags(t, t.get("rule"), None), **values)
        self.sides(cal, t, None, None)
        self.recurrence(cal, t, zone)
        # As Thunderbird 162 stores a date that is ticked off in its task list.
        for text in t.get("ticked", []):
            day, rid = clock(text), stored(clock(text), zone)
            own = {}
            for name, at in zip(("entry", "due"), task_times(t, day)):
                if at is not None:
                    own.update({f"todo_{name}": stored(at, zone), f"todo_{name}_tz": zone})
            self.row("cal_todos", cal_id=cal, id=t["id"], time_created=made(t), last_modified=t["modified"] * 10**6, title=t["title"], priority=t.get("prio"), privacy=t.get("cls"),
                     ical_status="COMPLETED", flags=self.flags(t, None, True), todo_completed=t["modified"] * 10**6, todo_completed_tz="UTC", recurrence_id=rid, recurrence_id_tz=zone, **own)
            self.sides(cal, {**t, "percent": 100}, rid, zone)


# --- Facts of calendar items ----------------------------------------------------------------------

def made(item):
    """Files of other programs often do not say when an item was made."""
    return None if item["created"] is None else item["created"] * 10**6


def is_done(t):
    return bool(t.get("done") or t.get("percent") == 100 or t.get("status") == "COMPLETED")


def task_times(t, day):
    """Start and due time of one date of a repeated task. Thunderbird gives each the hours of the first one, and counts them on the clock."""
    if not t.get("start") or not t.get("due"):
        return (day, None) if t.get("start") else (None, day)
    first, due, zone = clock(t["start"]), clock(t["due"]), t.get("tz", "UTC")
    return day, due if day == first else day + (due - first if zone == "floating" else recur.to_utc(due, zone) - recur.to_utc(first, zone))


def common(item):
    """What an event and a task share. "anywhere": texts that must be somewhere in the item."""
    anywhere = [value for _, value in item.get("x", [])]
    if item.get("url"):
        anywhere.append(item["url"])
    for p in [*([item["org"]] if item.get("org") else []), *item.get("att", [])]:
        anywhere += [v for v in (p.get("name"), p.get("mail"), p.get("uri")) if v]
    anywhere += item.get("links", [])
    for a in item.get("alarms", []):
        if a.get("text"):
            anywhere.append(a["text"])
    prio = item.get("prio") or 0
    return {"id": item["id"], "title": item.get("title", ""), "desc": item.get("desc"), "loc": item.get("loc"), "cats": item.get("cats", []), "anywhere": anywhere, "own": item.get("own", {}),
            "importance": 1 if prio in (0, 5) else 2 if prio < 5 else 0, "private": {"PRIVATE": 2, "CONFIDENTIAL": 3}.get(item.get("cls"), 0),
            "created": mailgen.filetime(item["modified"] if item["created"] is None else item["created"]), "modified": mailgen.filetime(item["modified"]),
            "files": [{"name": f["name"], "sha256": mailgen.sha(mailgen.file_bytes(f["data"]))} for f in item.get("files", [])]}


def event_facts(e):
    f = common(e)
    zone = "floating" if e.get("allday") else e["tz"]
    start, end = clock(e["start"]), clock(e["end"])
    dates = recur.expand(e["rule"], start, HORIZON, zone) if e.get("rule") else [start]
    gone = {clock(d) for d in e.get("deleted", [])}
    changed = {clock(c["day"]): c for c in e.get("changed", [])}
    # Thunderbird 162 and ESR 153 give each date of a series the hours that pass in the first one, and count them on the clock. The first date too.
    length = recur.to_utc(end, zone) - recur.to_utc(start, zone) if e.get("rule") and zone != "floating" else end - start
    out = []
    for day in dates:
        if day in gone:
            continue
        c = changed.get(day, {})
        at = clock(c["start"]) if c else day
        # Outlook says it in the title, and nowhere else in the calendar.
        word = "Canceled: " if e.get("status") == "CANCELLED" else ""
        out.append([ft(recur.to_utc(at, zone)), ft(recur.to_utc(at + (end - start if c else length), zone)), word + c.get("title", f["title"])])
    f.update(dates=sorted(out), series=bool(e.get("rule")), allday=bool(e.get("allday")), wall=e["start"], zone=zone,
             endless=bool(e.get("rule")) and not (e["rule"].get("count") or e["rule"].get("until")), busy=0 if e.get("transp") == "TRANSPARENT" else 2,
             tentative=e.get("status") == "TENTATIVE", people=[[p.get("name") or p["mail"], p["mail"]] for p in e.get("att", []) if p.get("mail")])
    alarms = e.get("alarms", [])
    f["reminder"] = None
    f["longReminder"] = any(-a.get("s", 0) >= 86400 for a in alarms)
    if len(alarms) == 1 and "s" in alarms[0] and not alarms[0].get("end") and alarms[0]["s"] <= 0 and alarms[0]["s"] % 60 == 0:
        before = datetime.timedelta(seconds=-alarms[0]["s"])
        if len(dates) == 1:                     # Thunderbird goes back on the clock, and Outlook counts the minutes that pass.
            before = recur.to_utc(start, zone) - recur.to_utc(start - before, zone)
        f["reminder"] = int(before.total_seconds()) // 60
    if e.get("status") == "CANCELLED":
        f["reminder"] = None                    # Thunderbird does not remind of these. The PST has the minutes, switched off.
    f["alarms"], f["cancelled"] = len(alarms), e.get("status") == "CANCELLED"
    f["features"] = sorted({k for k in ("allday", "rule", "deleted", "changed", "alarms", "att", "files", "links", "x", "own", "url", "cls", "prio", "status") if e.get(k)}
                           | ({"rule:" + e["rule"]["freq"]} if e.get("rule") else set()) | {"zone:" + zone})
    return f


def day_of(moment):
    """Outlook keeps the day of a task as midnight without a zone."""
    return ft(datetime.datetime(moment.year, moment.month, moment.day))


def here(utc):
    """The clock of this computer."""
    return datetime.datetime.fromtimestamp((utc - recur.EPOCH).total_seconds())


def task_facts(t):
    f = common(t)
    zone = t.get("tz", "UTC")
    done = is_done(t)
    percent = 100 if done else t.get("percent", 0)

    def day(key):
        return day_of(here(recur.to_utc(clock(t[key]), zone))) if t.get(key) else None
    f.update(start=day("start"), due=day("due"), done=done, percent=percent / 100, finished=ft(recur.to_utc(here(clock(t["done"])).replace(hour=0, minute=0, second=0), "floating")) if t.get("done") else None,
             status=2 if done else 1 if t.get("status") == "IN-PROCESS" or percent else 4 if t.get("status") == "CANCELLED" else 0, series=bool(t.get("rule")),
             alarms=len(t.get("alarms", [])))
    if t.get("rule"):
        r, first = t["rule"], clock(t.get("start") or t["due"])
        # The last day of the comparison is one of this computer, as in Outlook. In the zone of the task it can be the day before or after.
        last = int(day_of(HORIZON))
        dates = [d for d in recur.expand(r, first, HORIZON + datetime.timedelta(days=2), zone) if int(next(day_of(here(recur.to_utc(at, zone))) for at in task_times(t, d) if at)) <= last]
        f["alone"] = done and (len(dates) > 100 or not (r.get("count") or r.get("until")))      # one finished task stands for all of them, and the report says so
        # Outlook reminds by the clock of this computer, and Thunderbird by that of the task.
        f["movedReminder"] = bool(t.get("alarms")) and len({here(recur.to_utc(d, zone)).time() for d in dates}) > 1
        gone = {clock(d) for d in t.get("ticked", [])}
        # A date that is ticked off and is no date of the rule: the source has it as a finished date all the same, and so has the PST. The generator makes none,
        # but a case that was made smaller can have one, when its rule lost a part.
        beside = [] if f["alone"] else sorted(d for d in gone - set(recur.expand(r, first, max(gone | {first}) + datetime.timedelta(days=1), zone))
                                              if int(next(day_of(here(recur.to_utc(at, zone))) for at in task_times(t, d) if at)) <= last)
        f["dates"] = sorted([[*(at and day_of(here(recur.to_utc(at, zone))) for at in task_times(t, d)), done or d in gone] for d in (dates[:1] if f["alone"] else dates)]
                            + [[*(at and day_of(here(recur.to_utc(at, zone))) for at in task_times(t, d)), True] for d in beside], key=str)
    if t.get("status") == "CANCELLED":
        f["status"] = None                       # Outlook has no such state. The text is looked for instead.
    f["features"] = sorted({k for k in ("start", "due", "done", "percent", "status", "rule", "ticked", "alarms", "files", "links", "x", "own", "url", "cls", "prio") if t.get(k)})
    return f


# --- Contacts -------------------------------------------------------------------------------------

def mail_order(c):
    """The addresses as Thunderbird 162 orders them: by PREF, those without it last, and else as they are in the card."""
    kinds = c.get("mailKinds") or []
    def rank(i):
        found = re.search(r"PREF=(\d+)", kinds[i]) if i < len(kinds) else None
        return int(found[1]) if found else 101
    mails = c.get("mails", [])
    return [mails[i] for i in sorted(range(len(mails)), key=rank)]


def vcard(c):
    """vCard 4.0 as Thunderbird keeps it in abook.sqlite."""
    lines = ["BEGIN:VCARD", "VERSION:4.0", f"UID:{c['id']}"]
    if c.get("fn"):
        lines.append("FN:" + escape(c["fn"]))
    if c.get("n"):
        lines.append("N:" + ";".join(escape(x) for x in c["n"]))
    for key, name in (("nick", "NICKNAME"), ("note", "NOTE"), ("title", "TITLE"), ("role", "ROLE"), ("tz", "TZ")):
        if c.get(key):
            lines.append(f"{name}:{escape(c[key])}")
    if c.get("org"):
        lines.append("ORG:" + ";".join(escape(x) for x in c["org"]))
    for i, mail in enumerate(c.get("mails", [])):
        kinds = c.get("mailKinds")
        kind = ("PREF=1" if i == 0 else "") if kinds is None else kinds[i] if i < len(kinds) else ""
        lines.append(f"EMAIL{';' * bool(kind)}{kind}:{mail}")
    for kind, number in c.get("phones", []):
        lines.append(f"TEL{';TYPE=' + kind if kind else ''};VALUE=TEXT:{escape(number)}")
    for kind, parts in c.get("addresses", []):
        lines.append(f"ADR;TYPE={kind}:;;" + ";".join(escape(x) for x in parts))
    for kind, link in c.get("urls", []):
        lines.append(f"URL{';TYPE=' + kind if kind else ''};VALUE=URL:{link}")
    if c.get("birthday"):
        lines.append(f"BDAY;VALUE=DATE:{c['birthday']}")
    if c.get("anniversary"):
        lines.append(f"ANNIVERSARY;VALUE=DATE:{c['anniversary']}")
    if c.get("cats"):
        lines.append("CATEGORIES:" + ",".join(escape(x) for x in c["cats"]))
    for name, value in c.get("x", []):
        lines.append(f"{name}:{escape(value)}")
    if c.get("photo") is not None:
        lines.append("PHOTO;VALUE=URI:data:image/png;base64," + base64.b64encode(mailgen.file_bytes(c["photo"])).decode())
    return "\r\n".join([*lines, "END:VCARD"]) + "\r\n"


def contact_facts(c):
    names = c.get("n") or ["", "", "", "", ""]
    anywhere = [v for _, v in c.get("x", [])] + [v for v in (c.get("role"), c.get("tz"), c.get("nick"), c.get("title"), *names) if v]
    anywhere += c.get("org", []) + c.get("mails", []) + [n for _, n in c.get("phones", [])] + [u for _, u in c.get("urls", [])]
    anywhere += [x for _, parts in c.get("addresses", []) for x in parts if x] + c.get("custom", [])

    def date(text):
        return ft(clock(text)) if text else None
    return {"id": c["id"], "fn": c.get("fn", ""), "given": names[1], "surname": names[0], "middle": names[2], "prefix": names[3], "suffix": names[4],
            "nick": c.get("nick"), "mails": mail_order(c), "org": c.get("org", []), "title": c.get("title"), "note": c.get("note"), "cats": c.get("cats", []),
            "birthday": date(c.get("birthday")), "anniversary": date(c.get("anniversary")), "phones": c.get("phones", []), "anywhere": anywhere,
            "photo": mailgen.sha(mailgen.file_bytes(c["photo"])) if c.get("photo") is not None else None,
            "features": sorted(k for k in c if k not in ("id", "fn"))}


def write_book(path, book):
    db = connect(path)
    db.execute("PRAGMA user_version = 4")
    db.execute("CREATE TABLE cards (uid TEXT PRIMARY KEY, localId INTEGER)")
    db.execute("CREATE TABLE properties (card TEXT, name TEXT, value TEXT)")
    db.execute("CREATE TABLE lists (uid TEXT PRIMARY KEY, localId INTEGER, name TEXT, nickName TEXT, description TEXT)")
    db.execute("CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card))")
    for i, c in enumerate(book["cards"]):
        db.execute("INSERT INTO cards VALUES (?,?)", (c["id"], i + 1))
        rows = {"_vCard": vcard(c), "DisplayName": c.get("fn"), "PrimaryEmail": next(iter(mail_order(c)), None), "LastModifiedDate": str(c["modified"]),
                "PopularityIndex": "3", **{f"Custom{n + 1}": v for n, v in enumerate(c.get("custom", []))}}
        for name, value in rows.items():
            if value is not None:
                db.execute("INSERT INTO properties VALUES (?,?,?)", (c["id"], name, value))
    for i, group in enumerate(book.get("lists", [])):
        db.execute("INSERT INTO lists VALUES (?,?,?,?,?)", (group["id"], i + 1, group["name"], group.get("nick", ""), group.get("desc", "")))
        for member in group["members"]:
            db.execute("INSERT INTO list_cards VALUES (?,?)", (group["id"], member))
    db.commit()
    db.close()


def quote(text):
    return urllib.parse.quote(text, safe="")
