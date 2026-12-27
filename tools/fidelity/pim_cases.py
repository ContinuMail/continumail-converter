# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Synthetic calendars, contacts, tasks and saved searches for pim.py.

"fields" are the user-defined fields that CONVERSION-FIDELITY.md promises for what Outlook has no place for. "issues"
are the codes of the report. "expect" replaces a value that the general rules of pim.py cannot give, with the reason.
"""

import base64
import hashlib
import struct
import zlib

from pim import APPOINTMENT, COMMON, CONTACT, MEETING, PUBLIC, TASK, digest, ft, pimgen, written
from pimgen import clock

BASE = 1767600000       # 2026-01-05 08:00 UTC
CPH, NY, SYD, IND, LON = "Europe/Copenhagen", "America/New_York", "Australia/Sydney", "Asia/Kolkata", "Europe/London"
# A zone with the clock of this computer in winter and in summer.
HERE = next((z for z in ("UTC", CPH, NY, SYD, IND, LON) if all(pimgen.here(pimgen.recur.to_utc(clock(d), z)) == clock(d) for d in ("20270115T120000", "20270715T120000"))), "UTC")


def ev(title, start, end=None, tz=CPH, **more):
    number = zlib.crc32(title.encode())
    return {"id": f"{number:08x}", "title": title, "tz": tz, "start": start, "end": end, "created": BASE + number % 9999, "modified": BASE + 10000 + number % 7777, **more}


def day(title, start, end=None, **more):
    return ev(title, start + "T000000", end and end + "T000000", allday=True, **more)


def note(alarm):
    """A reminder as it stands in the source."""
    return "\r\n".join(pimgen.alarm(alarm).split("\r\n")[1:-2])


def ex(text):
    return ft(clock(text))


def person(name, **more):
    return {"name": name, "mail": name.split()[0].lower() + "@example.com", **more}


OLGA = person("Olga Organizer")      # the user
BOSS = person("Bodil Boss")
LONG = "A long title " + "0123456789" * 30
PNG = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==")
JPEG = bytes.fromhex("ffd8ffe000104a46494600010100000100010000ffd9")
PICTURE = "<html><body><p>Agenda</p><img src=\"cid:image001.png@01DC0000.00000000\"><img src=\"pictures/b.png\"></body></html>"
PICTURES = [{"name": "image001.png", "data": {"size": 300, "seed": 11}, "picture": ["image001.png@01DC0000.00000000", "", 4, 1]},
            {"name": "b.png", "data": {"size": 200, "seed": 12}, "picture": ["", "pictures/b.png", 5, 0]},
            {"name": "not shown.png", "data": {"size": 100, "seed": 13}, "picture": ["other", "", 4, 1], "shown": False}]
HTML = "<html><body><p>Agenda: <b>æøå</b></p></body></html>"

# A Global Object ID as Exchange makes it (MS-OXOCAL 2.2.1.27), for the date of a series on 2 March 2026. The second property has it without the date.
EXCHANGE = "040000008200E00074C5B7101A82E008{}0011223344556677000000000000000010000000AABBCCDDEEFF00112233445566778899"
IDS = [bytes.fromhex(EXCHANGE.format(date)) for date in ("07EA0302", "00000000")]

EVENTS = [
    # Time zones. The summer and the winter of both halves of the earth, half hours, and no zone at all.
    ev("zone winter", "20260112T090000", "20260112T103000"),
    ev("zone summer", "20260713T090000", "20260713T100000", NY),
    ev("zone two", "20260316T180000", "20260317T080000", NY, endtz=CPH),
    ev("zone utc", "20260401T120000", "20260401T130000", "UTC"),
    ev("zone south", "20261220T083000", "20261220T093000", SYD),
    ev("zone half", "20260601T093000", "20260601T100000", IND),
    ev("zone london", "20260329T003000", "20260329T030000", LON),
    ev("zone none", "20260811T140000", "20260811T150000", "floating", fields={"Time zone": "floating"}, issues={"event-floating-time": 1}),
    ev("zone seconds", "20260302T090015", "20260302T100045"),
    ev("zone old", "19990630T090000", "19990630T100000"),
    ev("zone far", "20480630T090000", "20480630T100000"),
    ev("no length", "20260302T150000", "20260302T150000"),
    # Whole days
    day("day one", "20260504", "20260505"),
    day("day three", "20260327", "20260330"),
    day("day no end", "20260506"),
    # What the time is
    ev("busy free", "20260303T090000", "20260303T100000", transp="TRANSPARENT"),
    ev("busy opaque", "20260303T090000", "20260303T100000", transp="OPAQUE", status="CONFIRMED", fields={"Status": "Confirmed"}),
    ev("busy tentative", "20260303T110000", "20260303T120000", status="TENTATIVE"),
    ev("cancelled", "20260303T130000", "20260303T140000", status="CANCELLED", fields={"Status": "Cancelled"}, issues={"event-cancelled": 1}),
    ev("Canceled: before", "20260303T150000", "20260303T160000", status="CANCELLED", fields={"Status": "Cancelled"}, issues={"event-cancelled": 1}),
    ev("private", "20260304T090000", "20260304T100000", cls="PRIVATE"),
    ev("confidential", "20260304T110000", "20260304T120000", cls="CONFIDENTIAL"),
    ev("public", "20260304T130000", "20260304T140000", cls="PUBLIC"),
    ev("prio high", "20260305T090000", "20260305T100000", prio=1),
    ev("prio three", "20260305T090000", "20260305T100000", prio=3, fields={"Priority": "3"}),
    ev("prio normal", "20260305T090000", "20260305T100000", prio=5),
    ev("prio low", "20260305T090000", "20260305T100000", prio=9),
    # Reminders
    ev("remind quarter", "20310306T090000", "20310306T100000", alarms=[{"s": -900}]),
    ev("remind day", "20310331T090000", "20310331T100000", alarms=[{"s": -86400}]),
    ev("remind start", "20310306T090000", "20310306T100000", alarms=[{"s": 0}]),
    ev("remind after", "20310306T090000", "20310306T100000", alarms=[{"s": 600}], fields={"Reminder": "10 minutes after the start"},
       expect={COMMON(0x8501): 0}, issues={"reminder-after-start": 1}),
    ev("remind end", "20310306T090000", "20310306T100000", alarms=[{"s": -300, "end": True}], fields={"Reminder": "55 minutes after the start"},
       expect={COMMON(0x8501): 0}, issues={"reminder-after-start": 1}),
    ev("remind fixed", "20310306T090000", "20310306T100000", alarms=[{"abs": "20310305T120000Z"}]),
    ev("remind two", "20310306T090000", "20310306T100000", alarms=[{"s": -3600}, {"s": -600}], fields={"Reminder": note({"s": -600})}, issues={"alarms-truncated": 1}),
    ev("remind text", "20310306T090000", "20310306T100000", alarms=[{"s": -900, "text": "Bring the key"}], fields={"Reminder": note({"s": -900, "text": "Bring the key"})}),
    ev("remind closed", "20260306T090000", "20260306T100000", alarms=[{"s": -900}], ack="20260306T080500", expect={
        COMMON(0x8501): 15, COMMON(0x8502): ex("20260306T080000"), COMMON(0x8503): False, COMMON(0x8560): ex("20260306T074500")}),
    ev("remind later", "20310306T090000", "20310306T100000", alarms=[{"s": -900}], ack="20310306T074600", x=[("X-MOZ-SNOOZE-TIME", "20310306T075500Z")],
       expect={COMMON(0x8560): ex("20310306T075500")}),
    # One that runs now: started long ago, with the next reminder still to come
    ev("remind running", "20260107T090000", "20260107T093000", alarms=[{"s": -900}], rule={"freq": "WEEKLY"}),
    ev("remind running gap", "20260108T090000", "20260108T093000", alarms=[{"s": -900}], rule={"freq": "DAILY", "interval": 5}),
    ev("remind over", "20260107T110000", "20260107T113000", alarms=[{"s": -900}], rule={"freq": "DAILY", "count": 3}),
    # People
    ev("people", "20260310T090000", "20260310T100000", org=OLGA, att=[
        person("Olga Organizer", part="ACCEPTED", role="CHAIR"), person("Rita Required", part="ACCEPTED", role="REQ-PARTICIPANT"),
        person("Oscar Optional", part="TENTATIVE", role="OPT-PARTICIPANT"), person("Dora Declined", part="DECLINED"), person("Nora Noreply", part="NEEDS-ACTION"),
        person("Room 5", part="ACCEPTED", type="ROOM")], issues={"attendee-duplicate-omitted": 1}),
    ev("people no name", "20260310T090000", "20260310T100000", org={"mail": "org@example.com"}, att=[{"mail": "guest@example.com", "part": "ACCEPTED"}], answer=0),
    ev("people cancelled", "20260310T110000", "20260310T120000", org=OLGA, att=[person("Rita Required", part="ACCEPTED")], status="CANCELLED",
       fields={"Status": "Cancelled"}, issues={"event-cancelled": 1}),
    ev("people series", "20260310T130000", "20260310T140000", org=OLGA, att=[person("Rita Required")], rule={"freq": "DAILY", "count": 3}),
    ev("people exchange", "20260302T090000", "20260302T100000", org=OLGA, att=[person("Rita Required", part="ACCEPTED")], id=EXCHANGE.format("07EA0302"),
       x=[("SEQUENCE", "3"), ("X-MICROSOFT-DISALLOW-COUNTER", "TRUE")],
       expect={APPOINTMENT(0x8201): 3, APPOINTMENT(0x825A): True, MEETING % 3: digest(IDS[0]), MEETING % 0x23: digest(IDS[1])}),
    # Meetings of somebody else: what the user answered, and no "send" or "cancel" for them in Outlook.
    ev("guest accepted", "20260311T090000", "20260311T100000", org=BOSS, att=[person("Olga Organizer", part="ACCEPTED"), person("Rita Required", part="DECLINED")],
       x=[("X-MOZ-RECEIVED-DTSTAMP", "20260102T080910Z")], answer=3),
    ev("guest tentative", "20260311T100000", "20260311T110000", org=BOSS, att=[person("Olga Organizer", part="TENTATIVE")], answer=2),
    ev("guest declined", "20260311T110000", "20260311T120000", org=BOSS, att=[person("Olga Organizer", part="DECLINED")], answer=4),
    ev("guest silent", "20260311T120000", "20260311T130000", org=BOSS, att=[person("Olga Organizer", part="NEEDS-ACTION")], answer=5),
    ev("guest cancelled", "20260311T130000", "20260311T140000", org=BOSS, att=[person("Olga Organizer", part="ACCEPTED")], status="CANCELLED",
       fields={"Status": "Cancelled"}, issues={"event-cancelled": 1}, answer=3),
    ev("guest nowhere", "20260311T140000", "20260311T150000", org=BOSS, att=[person("Rita Required", part="ACCEPTED")], answer=0),
    # Texts, categories, files
    ev("texts", "20260311T090000", "20260311T100000", desc="First line\nSecond line, with æøå and 日本", loc="Room 5, 2nd floor; left", cats=["Work", "Büro, Köln"],
       url="https://example.com/event", x=[("X-LIC-ERROR", "odd"), ("COMMENT", "a comment")], fields={"URL": "https://example.com/event", "X-LIC-ERROR": "odd", "Comment": "a comment", "Category": "Büro, Köln"}),
    ev("html", "20260311T110000", "20260311T120000", desc="Agenda: æøå", html=HTML, expect={"0x1013": digest(HTML.encode()), "0x1016": 3}),
    ev(LONG, "20260311T130000", "20260311T140000", fields={"Title": LONG}),
    ev("files", "20260311T150000", "20260311T160000", files=[{"name": "report.pdf", "data": {"size": 5000, "seed": 7}}, {"name": "note.txt", "data": {"text": "plain"}}],
       links=["https://example.com/doc.html"]),
    ev("pictures", "20260311T170000", "20260311T173000", desc="Agenda", html=PICTURE, files=PICTURES, expect={"0x1013": digest(PICTURE.encode()), "0x1016": 3}),
    ev("related", "20260311T170000", "20260311T180000", relations=["RELATED-TO:other@example.com"], fields={"Related to": "RELATED-TO:other@example.com"}),
    # Series
    ev("daily", "20260302T090000", "20260302T093000", rule={"freq": "DAILY", "count": 5}),
    ev("every 3 days", "20260303T220000", "20260304T010000", rule={"freq": "DAILY", "interval": 3, "until": "20260401T210000Z"}),
    ev("series no zone", "20260326T100000", "20260326T110000", "floating", rule={"freq": "DAILY", "count": 6}, fields={"Time zone": "floating"}, issues={"event-floating-time": 1}),
    ev("daily summer", "20260327T080000", "20260327T090000", rule={"freq": "DAILY", "until": "20260402T070000Z"}),
    ev("weekly", "20260302T090000", "20260302T100000", NY, rule={"freq": "WEEKLY", "interval": 2, "byday": ["MO", "WE", "FR"], "until": "20260601T130000Z"}),
    ev("weekly sunday", "20260308T090000", "20260308T100000", rule={"freq": "WEEKLY", "interval": 2, "byday": ["SU", "MO"], "count": 6}),
    ev("weekly endless", "20260305T200000", "20260305T210000", rule={"freq": "WEEKLY"}),
    ev("workdays", "20260302T083000", "20260302T084500", rule={"freq": "WEEKLY", "byday": ["MO", "TU", "WE", "TH", "FR"], "count": 12}),
    ev("monthly date", "20260115T100000", "20260115T110000", rule={"freq": "MONTHLY", "count": 6}),
    ev("monthly third", "20260331T100000", "20260331T110000", rule={"freq": "MONTHLY", "interval": 3, "bymonthday": [-1], "count": 4}),
    ev("monthly last friday", "20260130T140000", "20260130T150000", rule={"freq": "MONTHLY", "byday": ["-1FR"], "count": 5}),
    ev("monthly second tuesday", "20260113T140000", "20260113T150000", SYD, rule={"freq": "MONTHLY", "interval": 2, "byday": ["2TU"], "count": 6}),
    ev("yearly", "20260517T120000", "20260517T130000", rule={"freq": "YEARLY", "count": 4}),
    ev("yearly nth", "20261126T120000", "20261126T130000", NY, rule={"freq": "YEARLY", "byday": ["4TH"], "bymonth": [11], "count": 3}),
    ev("yearly second", "20270228T120000", "20270228T130000", rule={"freq": "YEARLY", "interval": 2, "count": 3}),
    day("birthday", "20200229", "20200301", rule={"freq": "YEARLY", "interval": 4}, issues={"series-dates-unchecked": 1}),
    day("days off", "20260401", "20260403", rule={"freq": "WEEKLY", "count": 4}, deleted=["20260415T000000"]),
    ev("deleted", "20260302T090000", "20260302T100000", rule={"freq": "DAILY", "count": 8}, deleted=["20260304T090000", "20260302T090000", "20260309T090000"], parts=[
        {"start": "20260303T090000", "end": "20260303T100000", "rule": {"freq": "DAILY", "count": 6}, "deleted": ["20260304T090000"]}]),
    ev("series remind", "20310303T090000", "20310303T100000", rule={"freq": "WEEKLY", "count": 4}, alarms=[{"s": -1800}], deleted=["20310303T090000"], parts=[
        {"start": "20310310T090000", "end": "20310310T100000", "rule": {"freq": "WEEKLY", "count": 3}, "deleted": None}]),
    ev("series private", "20260302T090000", "20260302T100000", rule={"freq": "WEEKLY", "count": 2}, cls="PRIVATE", loc="Here", transp="TRANSPARENT", desc="Text", cats=["Work"],
       files=[{"name": "plan.txt", "data": {"text": "plan"}}]),
    # Changed dates
    ev("changed time", "20260302T090000", "20260302T100000", rule={"freq": "WEEKLY", "byday": ["MO"], "count": 6}, deleted=["20260309T090000"],
       changed=[{"day": "20260316T090000", "start": "20260317T110000", "end": "20260317T123000"}]),
    ev("changed summer", "20260316T090000", "20260316T100000", rule={"freq": "WEEKLY", "count": 4}, changed=[{"day": "20260330T090000", "start": "20260328T090000", "end": "20260328T100000"}]),
    ev("changed texts", "20260302T090000", "20260302T100000", loc="Room 1", desc="Old", rule={"freq": "DAILY", "count": 6}, changed=[
        {"day": "20260303T090000", "title": "changed title æ"}, {"day": "20260304T090000", "loc": "Room 日本"}, {"day": "20260305T090000", "desc": "New text"}]),
    ev("changed state", "20310303T090000", "20310303T100000", alarms=[{"s": -900}], rule={"freq": "DAILY", "count": 6}, changed=[
        {"day": "20310304T090000", "transp": "TRANSPARENT"}, {"day": "20310305T090000", "alarms": [{"s": -7200}]}, {"day": "20310306T090000", "alarms": []}]),
    ev("changed people", "20260302T090000", "20260302T100000", rule={"freq": "DAILY", "count": 4}, issues={"occurrence-separate": 1}, parts=[
        {"deleted": ["20260304T090000"], "changed": None}, {"start": "20260304T090000", "end": "20260304T100000", "rule": None, "changed": None, "cls": "PRIVATE"}],
       changed=[{"day": "20260304T090000", "cls": "PRIVATE"}]),
    day("changed days", "20260401", "20260402", rule={"freq": "WEEKLY", "count": 4}, changed=[{"day": "20260408T000000", "start": "20260409T000000", "end": "20260411T000000"}]),
    ev("changed south", "20260325T200000", "20260325T210000", SYD, rule={"freq": "WEEKLY", "count": 4}, changed=[{"day": "20260408T200000", "start": "20260408T230000", "end": "20260409T010000"}]),
    ev("changed importance", "20260302T090000", "20260302T100000", prio=9, rule={"freq": "DAILY", "count": 3}, changed=[{"day": "20260303T090000", "prio": 1}]),
    ev("changed html", "20260302T090000", "20260302T100000", desc="Old", rule={"freq": "DAILY", "count": 3}, changed=[
        {"day": "20260303T090000", "desc": "Agenda: æøå", "html": HTML, "expect": {"0x1013": digest(HTML.encode()), "0x1016": 3}}]),
    # The people, answers and files of one date
    ev("date answered", "20270301T090000", "20270301T100000", org=BOSS, att=[person("Olga Organizer", part="ACCEPTED"), person("Rita Required", part="ACCEPTED")], answer=3, rule={"freq": "WEEKLY", "count": 4},
       changed=[{"day": "20270308T090000", "att": [person("Olga Organizer", part="DECLINED"), person("Rita Required", part="ACCEPTED")], "answer": 4}]),
    ev("date without me", "20270302T090000", "20270302T100000", org=BOSS, att=[person("Olga Organizer", part="ACCEPTED"), person("Rita Required", part="ACCEPTED")], answer=3, rule={"freq": "WEEKLY", "count": 4},
       changed=[{"day": "20270309T090000", "att": [person("Rita Required", part="ACCEPTED")], "answer": 0}]),
    ev("date guests", "20270303T090000", "20270303T100000", org=person("Olga Organizer"), att=[person("Rita Required", part="ACCEPTED"), person("Otto Optional", part="ACCEPTED")], rule={"freq": "WEEKLY", "count": 4},
       changed=[{"day": "20270310T090000", "att": [person("Rita Required", part="DECLINED"), person("Nina New", part="TENTATIVE")]}, {"day": "20270317T090000", "att": []}]),
    ev("date files", "20270304T090000", "20270304T100000", files=[{"name": "all.txt", "data": {"text": "all"}}], rule={"freq": "WEEKLY", "count": 5}, changed=[
        {"day": "20270311T090000", "title": "date files same"}, {"day": "20270318T090000", "files": [{"name": "own.txt", "data": {"text": "own"}}]}, {"day": "20270325T090000", "files": []}]),
    # What Outlook 16 shows for one date of a series
    ev("date is a meeting", "20270301T110000", "20270301T120000", rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270308T110000", "org": OLGA, "att": [person("Rita Required", part="ACCEPTED"), person("Otto Optional", role="OPT-PARTICIPANT")]}]),
    ev("date is an invitation", "20270302T110000", "20270302T120000", rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270309T110000", "org": BOSS, "att": [person("Olga Organizer", part="ACCEPTED")], "answer": 3, "x": [("X-MOZ-RECEIVED-DTSTAMP", "20270102T080910Z")]}]),
    ev("date cancelled", "20270303T110000", "20270303T120000", rule={"freq": "WEEKLY", "count": 4}, fields={"Status on 2027-03-10": "Cancelled"}, issues={"event-cancelled": 1}, changed=[
        {"day": "20270310T110000", "status": "CANCELLED"}]),
    ev("date cancelled by me", "20270304T110000", "20270304T120000", org=OLGA, att=[person("Rita Required", part="ACCEPTED")], rule={"freq": "WEEKLY", "count": 4},
       fields={"Status on 2027-03-11": "Cancelled"}, issues={"event-cancelled": 1}, changed=[{"day": "20270311T110000", "status": "CANCELLED"}]),
    ev("date cancelled by the boss", "20270305T110000", "20270305T120000", org=BOSS, att=[person("Olga Organizer", part="ACCEPTED")], answer=3, rule={"freq": "WEEKLY", "count": 4},
       fields={"Status on 2027-03-12": "Cancelled"}, issues={"event-cancelled": 1}, changed=[{"day": "20270312T110000", "status": "CANCELLED"}]),
    ev("date without other times", "20270301T130000", "20270301T140000", org=OLGA, att=[person("Rita Required", part="ACCEPTED")], rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270308T130000", "x": [("X-MICROSOFT-DISALLOW-COUNTER", "TRUE")], "expect": {APPOINTMENT(0x825A): True}}]),
    ev("date is a whole day", "20270302T130000", "20270302T140000", tz=HERE, rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270309T130000", "start": "20270309T000000", "end": "20270311T000000", "allday": True}]),
    day("date has a time", "20270303", "20270304", tz=HERE, rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270310T000000", "start": "20270310T090000", "end": "20270310T103000", "allday": False}]),
    # More of what one date can have: roles, names and people without an address, whole days in another zone, "other times" again, and what takes place all the same
    ev("date with other roles", "20270303T130000", "20270303T140000", org=OLGA, att=[person("Rita Required", part="ACCEPTED"), {"name": "Nina Nowhere", "mail": "", "part": "ACCEPTED"}], rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270310T130000", "att": [{"name": "Rita Renamed", "mail": "rita@example.com", "role": "OPT-PARTICIPANT", "part": "ACCEPTED"}, {"name": "Nina Nowhere", "mail": "", "part": "DECLINED"}, {"name": "Otto Only", "mail": ""}]}]),
    ev("date by nobody known", "20270304T130000", "20270304T140000", rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270311T130000", "org": {"name": "Bodil Boss", "mail": ""}, "att": [person("Rita Required", part="ACCEPTED")]}]),
    ev("date without somebody", "20270305T130000", "20270305T140000", org=OLGA, att=[person("Rita Required", part="ACCEPTED"), {"name": "Nina Nowhere", "mail": "", "part": "ACCEPTED"}], rule={"freq": "WEEKLY", "count": 4}, issues={"occurrence-separate": 1}, parts=[
        {"deleted": ["20270312T130000"], "changed": None}, {"start": "20270312T130000", "end": "20270312T140000", "rule": None, "changed": None, "att": [person("Rita Required", part="ACCEPTED")]}],
       changed=[{"day": "20270312T130000", "att": [person("Rita Required", part="ACCEPTED")]}]),
    ev("date whole in India", "20270301T143000", "20270301T153000", "Asia/Kolkata", rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270308T143000", "start": "20270308T000000", "end": "20270309T000000", "allday": True}]),
    ev("date whole in Arizona", "20270302T080000", "20270302T090000", "America/Phoenix", alarms=[{"s": -900}], rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270309T080000", "start": "20270309T000000", "end": "20270311T000000", "allday": True}]),
    ev("date whole in New York", "20270307T080000", "20270307T090000", "America/New_York", rule={"freq": "WEEKLY", "count": 4}, changed=[
        {"day": "20270314T080000", "start": "20270314T000000", "end": "20270315T000000", "allday": True}, {"day": "20270328T080000", "start": "20270328T000000", "end": "20270329T000000", "allday": True}]),
    ev("date with other times", "20270302T150000", "20270302T160000", org=OLGA, att=[person("Rita Required", part="ACCEPTED")], x=[("X-MICROSOFT-DISALLOW-COUNTER", "TRUE")], rule={"freq": "WEEKLY", "count": 4},
       expect={APPOINTMENT(0x825A): True}, changed=[{"day": "20270309T150000", "x": [], "expect": {APPOINTMENT(0x825A): False}}]),
    ev("date takes place", "20270303T150000", "20270303T160000", status="CANCELLED", rule={"freq": "WEEKLY", "count": 4}, fields={"Status": "Cancelled", "Status on 2027-03-10": "Not cancelled"},
       issues={"event-cancelled": 1}, changed=[{"day": "20270310T150000", "status": None}]),
    ev("date of the boss takes place", "20270304T150000", "20270304T160000", org=BOSS, att=[person("Olga Organizer", part="ACCEPTED")], answer=3, status="CANCELLED", rule={"freq": "WEEKLY", "count": 4},
       fields={"Status": "Cancelled", "Status on 2027-03-11": "Confirmed"}, issues={"event-cancelled": 1}, changed=[{"day": "20270311T150000", "status": "CONFIRMED"}]),
    # Rules that Outlook does not have
    ev("split", "20260101T090000", "20260101T100000", rule={"freq": "MONTHLY", "bymonthday": [1, 15], "count": 6}, issues={"recurrence-split": 1}, parts=[
        {"rule": {"freq": "MONTHLY", "bymonthday": [1], "count": 3}},
        {"start": "20260115T090000", "end": "20260115T100000", "rule": {"freq": "MONTHLY", "bymonthday": [15], "count": 3}}]),
    ev("extra date", "20260302T090000", "20260302T100000", rule={"freq": "DAILY", "count": 3}, rdates=["20260320T090000"], issues={}, parts=[
        {"rule": {"freq": "DAILY", "count": 19}, "deleted": [f"202603{d:02}T090000" for d in range(5, 20)]}]),
]


def td(title, **more):
    number = zlib.crc32(title.encode())
    return {"id": f"{number:08x}", "title": title, "tz": CPH, "created": BASE + number % 9999, "modified": BASE + 10000 + number % 7777, **more}


TASKS = [
    td("task plain"),
    td("task due", due="20260320T120000"),
    td("task both", start="20260316T080000", due="20260320T170000"),
    td("task start only", start="20260316T080000"),
    td("task no zone", start="20260316T000000", due="20260320T000000", tz="floating"),
    td("task late", start="20260316T200000", due="20260320T200000", tz=NY),
    td("task done", start="20260316T080000", due="20260320T170000", done="20260318T140000", percent=100, status="COMPLETED"),
    td("task done early", done="20260318T233000"),
    td("task done no date", percent=100),
    td("task part", percent=35, status="IN-PROCESS"),
    td("task part only", percent=70),
    td("task part needs action", percent=70, status="NEEDS-ACTION", fields={"Status": "NEEDS-ACTION"}),
    td("task begun", status="IN-PROCESS", percent=0),
    td("task cancelled", status="CANCELLED", fields={"Status": "Cancelled"}, expect={TASK(0x8101): 4}, issues={"task-cancelled": 1}),     # documented: deferred
    td("task needs action", status="NEEDS-ACTION"),
    td("task high", prio=1), td("task low", prio=9), td("task seven", prio=7, fields={"Priority": "7"}),
    td("task private", cls="PRIVATE"), td("task confidential", cls="CONFIDENTIAL"),
    td("task texts", desc="Line one\nLine two æ", cats=["Work", "Home"], loc="Shop", url="https://example.com/task",
       fields={"Location": "Shop", "URL": "https://example.com/task"}),
    td("task html", desc="Agenda: æøå", html=HTML, expect={"0x1013": digest(HTML.encode()), "0x1016": 3}),
    td("task files", files=[{"name": "list.txt", "data": {"text": "milk"}}], links=["https://example.com/list.html"]),
    td("task pictures", desc="Agenda", html=PICTURE, files=PICTURES, expect={"0x1013": digest(PICTURE.encode()), "0x1016": 3}, issues={"task-picture-not-shown": 1}),
    td("task remind", start="20310316T080000", due="20310320T170000", alarms=[{"s": -900}]),
    td("task remind due", start="20310316T080000", due="20310320T170000", alarms=[{"s": -3600, "end": True}]),
    td("task remind fixed", due="20310320T170000", alarms=[{"abs": "20310319T060000Z"}]),
    td("task daily", start="20260316T080000", due="20260316T170000", rule={"freq": "DAILY", "count": 4}),
    td("task weekly", start="20260316T080000", due="20260317T170000", rule={"freq": "WEEKLY", "interval": 2, "byday": ["MO", "TH"], "until": "20260601T060000Z"}),
    td("task weekly sunday", start="20260316T080000", due="20260316T170000", rule={"freq": "WEEKLY", "interval": 2, "byday": ["MO", "SU"], "count": 6}),
    td("task monthly", start="20260331T080000", due="20260331T170000", rule={"freq": "MONTHLY", "bymonthday": [-1]}),
    td("task yearly", start="20260517T080000", due="20260517T170000", rule={"freq": "YEARLY", "count": 3}),
]


def card(name, *lines, props=None, **more):
    number = zlib.crc32(name.encode())
    return {"id": f"{number:08x}-0000-4000-8000-000000000000", "name": name, "lines": ["FN:" + name.replace(",", "\\,"), *lines], "modified": BASE + number % 9999, "props": props or {}, **more}


CERTIFICATE = (
    "MIIB+jCCAZ+gAwIBAgIUYF/l2DiYwWt6YMCHg4giGXKyBnMwCgYIKoZIzj0EAwIwMjEQMA4GA1UEAwwHS2ltIEtleTEeMBwGCSqGSIb3DQEJARYPa2ltQGV4YW1wbGUuY29tMB4XDTI2MTIyNjAzMD"
    "kzMloXDTM2MTIyMzAzMDkzMlowMjEQMA4GA1UEAwwHS2ltIEtleTEeMBwGCSqGSIb3DQEJARYPa2ltQGV4YW1wbGUuY29tMFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEYAjN7Zx09ddbicHYwCcX"
    "vFiuXJO5WFUKqlesxIFdjKOe/pf5yK33J4ApDX3b44bXZcDm3RBYfuHTkMT7R8xhiaOBkjCBjzAdBgNVHQ4EFgQUyJNGYK1xmgEIJI16MgYnz2H0Pi0wHwYDVR0jBBgwFoAUyJNGYK1xmgEIJI16Mg"
    "Ynz2H0Pi0wDwYDVR0TAQH/BAUwAwEB/zALBgNVHQ8EBAMCA4gwEwYDVR0lBAwwCgYIKwYBBQUHAwQwGgYDVR0RBBMwEYEPa2ltQGV4YW1wbGUuY29tMAoGCCqGSM49BAMCA0kAMEYCIQD3tbqeg/kW"
    "xLWI7Y+1my4GTjb/9IMESHC6yNq83qWTbgIhANaX4CLnYYTHyzwcNGTyWgsr8J90GItr9AGfHahZ8kWt")


def certificate(found):
    """MS-OXOABK 2.2.4.36: version, encoding, default, and the certificate for encryption. Outlook 16 listed one of this form."""
    wanted = b"".join(struct.pack("<HH", tag, len(data) + 4) + data for tag, data in
                      [(1, b"\1\0\0\0"), (6, b"\1\0\0\0"), (0x20, b"\1\0\0\0"), (3, base64.b64decode(CERTIFICATE))])
    values = [base64.b64decode(v["base64"]) if "base64" in v else bytes.fromhex(v["hex"]) if "hex" in v else v for v in found]
    return None if values == [wanted] or [v.get("sha256") if isinstance(v, dict) else None for v in values] == [hashlib.sha256(wanted).hexdigest()] else "another certificate"


C = CONTACT
CARDS = [
    card("Dr. Anna Maria Berg Jr.", "N:Berg;Anna;Maria;Dr.;Jr.", "NICKNAME:Ann", "ORG:Example Ltd;Sales;North", "TITLE:Manager", "ROLE:Engineer",
         props={"0x3A11": "Berg", "0x3A06": "Anna", "0x3A44": "Maria", "0x3A45": "Dr.", "0x3A05": "Jr.", "0x3A4F": "Ann", "0x3A16": "Example Ltd", "0x3A18": "Sales; North",
                "0x3A17": "Manager", "0x3A46": "Engineer"}),
    card("Åse Ø 日本", "N:Ø;Åse;;;", props={"0x3A11": "Ø", "0x3A06": "Åse"}),
    card("Semi, Colon", "N:Semi\\;Colon;A\\,B;;;", props={"0x3A11": "Semi;Colon", "0x3A06": "A,B"}),
    card("All phones", "TEL;TYPE=work;VALUE=TEXT:+45 11 11 11 11", "TEL;TYPE=home;VALUE=TEXT:+45 22 22 22 22", "TEL;TYPE=cell;VALUE=TEXT:+45 33 33 33 33",
         "TEL;TYPE=pager;VALUE=TEXT:+45 44 44 44 44", "TEL;VALUE=TEXT:+45 55 55 55 55", "TEL;TYPE=work,fax;VALUE=TEXT:+45 66 66 66 66",
         "TEL;TYPE=home,fax;VALUE=TEXT:+45 77 77 77 77", "TEL;TYPE=fax;VALUE=TEXT:+45 88 88 88 88",
         props={"0x3A08": "+45 11 11 11 11", "0x3A09": "+45 22 22 22 22", "0x3A1C": "+45 33 33 33 33", "0x3A21": "+45 44 44 44 44", "0x3A1F": "+45 55 55 55 55",
                "0x3A24": "+45 66 66 66 66", "0x3A25": "+45 77 77 77 77", "0x3A23": "+45 88 88 88 88"}),
    card("Two of each", "TEL;TYPE=work;VALUE=TEXT:101", "TEL;TYPE=work;VALUE=TEXT:102", "TEL;TYPE=home;VALUE=TEXT:201", "TEL;TYPE=home;VALUE=TEXT:202",
         props={"0x3A08": "101", "0x3A1B": "102", "0x3A09": "201", "0x3A2F": "202"}),
    card("One mail", "EMAIL;PREF=1:one@example.com", mails=["one@example.com"]),
    card("Three mails", "EMAIL;PREF=1:first@example.com", "EMAIL:second@example.org", "EMAIL:third@example.net", mails=["first@example.com", "second@example.org", "third@example.net"]),
    card("Work address", "ADR;TYPE=work:Box 5;;Main Street 1;Aarhus;Jutland;8000;Denmark",
         props={C(0x8045): "Main Street 1", C(0x8046): "Aarhus", C(0x8047): "Jutland", C(0x8048): "8000", C(0x8049): "Denmark", C(0x804A): "Box 5", "0x3A2B": "Box 5",
                C(0x801B): written("Main Street 1", "Aarhus", "Jutland", "8000", "Denmark", "Box 5"), C(0x8022): 2,
                "0x3A29": "Main Street 1", "0x3A27": "Aarhus", "0x3A28": "Jutland", "0x3A2A": "8000", "0x3A26": "Denmark", "0x3A15": written("Main Street 1", "Aarhus", "Jutland", "8000", "Denmark", "Box 5")}),
    card("Home address", "ADR;TYPE=home:Box 7;;Side Street 2;Odense;Funen;5000;Denmark",
         props={"0x3A5D": "Side Street 2", "0x3A59": "Odense", "0x3A5C": "Funen", "0x3A5B": "5000", "0x3A5A": "Denmark", "0x3A5E": "Box 7", C(0x801A): written("Side Street 2", "Odense", "Funen", "5000", "Denmark", "Box 7"), C(0x8022): 1,
                "0x3A29": "Side Street 2", "0x3A27": "Odense", "0x3A28": "Funen", "0x3A2A": "5000", "0x3A26": "Denmark", "0x3A2B": "Box 7", "0x3A15": written("Side Street 2", "Odense", "Funen", "5000", "Denmark", "Box 7")}),
    card("Other address", "ADR:Box 9;;Third Street 3;Ribe;West;6760;Denmark",
         props={"0x3A63": "Third Street 3", "0x3A5F": "Ribe", "0x3A62": "West", "0x3A61": "6760", "0x3A60": "Denmark", "0x3A64": "Box 9", "0x3A2B": "Box 9",
                C(0x801C): written("Third Street 3", "Ribe", "West", "6760", "Denmark", "Box 9"), C(0x8022): 3,
                "0x3A29": "Third Street 3", "0x3A27": "Ribe", "0x3A28": "West", "0x3A2A": "6760", "0x3A26": "Denmark", "0x3A15": written("Third Street 3", "Ribe", "West", "6760", "Denmark", "Box 9")}),
    card("Flat address", "ADR;TYPE=home:;3rd floor;Side Street 2;Odense;;5000;",
         props={"0x3A5D": "3rd floor\r\nSide Street 2", "0x3A59": "Odense", "0x3A5B": "5000", C(0x801A): written("Side Street 2", "3rd floor", "Odense", "5000"), C(0x8022): 1,
                "0x3A29": "3rd floor\r\nSide Street 2", "0x3A27": "Odense", "0x3A2A": "5000", "0x3A15": written("Side Street 2", "3rd floor", "Odense", "5000")},
         fields={"Home address extension": "3rd floor"}),
    card("Many mails", *(f"EMAIL:m{i}@example.com" for i in range(1, 6)), mails=[f"m{i}@example.com" for i in range(1, 6)], fields={"E-mail 4": "m4@example.com", "E-mail 5": "m5@example.com"}),
    card("Pages and chat", "URL;TYPE=work;VALUE=URL:https://example.com/work", "URL;TYPE=home;VALUE=URL:https://example.org/home", "IMPP:xmpp:chat@example.com", "LANG:da", "GENDER:F",
         props={"0x3A51": "https://example.com/work", C(0x802B): "https://example.com/work", "0x3A50": "https://example.org/home", C(0x8062): "xmpp:chat@example.com", "0x3A0C": "da",
                "0x3A4D": 1}),
    # No name at all: the company stands for the contact, and "file as" names that property (MS-OXOCNTC 2.2.1.1.12).
    {**card("Only Ltd", props={"0x0037": "Only Ltd", "0x3A16": "Only Ltd", C(0x8005): "Only Ltd", C(0x8006): 0x3A16}), "title": "Only Ltd", "name": None, "lines": ["ORG:Only Ltd"]},
    card("Man", "GENDER:M", props={"0x3A4D": 2}),
    card("Born winter", "BDAY;VALUE=DATE:19800229", "ANNIVERSARY;VALUE=DATE:20050716", birthday="19800229", anniversary="20050716"),
    card("Born before 1970", "BDAY;VALUE=DATE:19450508", birthday="19450508"),
    card("Born without year", "BDAY;VALUE=DATE:--0412", birthday="16040412", fields={"Birthday": "--0412"},      # 1604 stands for "no year"
         issues={"contact-birthday-without-year": 1}),
    card("Notes", "NOTE:Line one\\nLine two\\, with æøå\\; end", "CATEGORIES:Friends,Work\\, old",
         props={"0x1000": "Line one\r\nLine two, with æøå; end", PUBLIC + "Keywords": ["Friends", "Work\u201a old"]}, fields={"Category": "Work, old"}),
    card("Photo png", "PHOTO;VALUE=URI:data:image/png;base64," + base64.b64encode(PNG).decode(), photo=(PNG, ".png", "image/png")),
    card("Photo jpeg", "PHOTO;VALUE=URI:data:image/jpeg;base64," + base64.b64encode(JPEG).decode(), photo=(JPEG, ".jpg", "image/jpeg")),
    card("Kim Key", "KEY:data:application/pkix-cert;base64," + CERTIFICATE, props={"0x3A70": certificate}),
    card("Own fields", "X-CUSTOM1:one", "X-CUSTOM2:two", "X-CUSTOM3:three", "X-CUSTOM4:four", "TZ:Europe/Copenhagen", "X-ODD:odd value",
         props={C(0x804F): "one", C(0x8050): "two", C(0x8051): "three", C(0x8052): "four"}, fields={"Time zone": "Europe/Copenhagen", "X-ODD": "odd value"}),
]
LISTS = [
    {"id": "list-1", "name": "Team", "nick": "crew", "desc": "The whole team", "members": [CARDS[6]["id"], CARDS[5]["id"]], "fields": {"Nickname": "crew"}},
    {"id": "list-2", "name": "One without mail", "members": [CARDS[5]["id"], CARDS[1]["id"]]},
    {"id": "list-3", "name": "Empty", "members": []},
]

# MS-OXCDATA 2.12: 4 is "equal" in a property restriction. PidTagMessageFlags, FlagStatus, LastVerbExecuted, Importance.
FLAGS, FLAG, VERB, RANK = 0x0E070003, 0x10900003, 0x10810003, 0x00170003
UNREAD, READ = ["bits", 0, FLAGS, 1], ["not", ["bits", 0, FLAGS, 1]]


def words(how, number, text):
    """MS-OXCDATA 2.12.4: 0x10000 is "without case", and then 0 the whole value, 1 a part of it, 2 its beginning."""
    tag = number << 16 | 0x1F
    return ["content", how, tag, [tag, text]]


def author(how, text):
    return ["or", words(how, 0x0042, text), words(how, 0x0065, text)]


def number(tag, value):
    return ["property", 4, tag, [tag, value]]


REPLIED = ["or", number(VERB, 102), number(VERB, 103)]
ALPHA, BETA, DEEP = ["Local Folders", "Alpha"], ["Local Folders", "Beta æ"], ["Local Folders", "Alpha", "Deep"]


def tagged(name):
    """PidNameKeywords has a number of its own in every PST. A value of a list is compared with 0x101F (MS-OXCDATA 2.12.5)."""
    def tree(dump):
        keywords = next(int(n, 16) for n, key in dump["names"].items() if key == PUBLIC + "Keywords") << 16
        return ["property", 4, keywords | 0x101F, [keywords | 0x1F, name]]
    return tree


def seek(name, terms, tree=None, folders=(ALPHA,), **more):
    return {"name": name, "terms": terms, "tree": tree, "folders": list(folders), **more}


SEARCHES = [
    seek("unread", "AND (status,isn't,read)", UNREAD),
    seek("read", "AND (status,is,read)", READ),
    seek("star", "AND (status,is,flagged)", number(FLAG, 2)),
    seek("no star", "AND (status,isn't,flagged)", ["not", number(FLAG, 2)]),
    seek("replied", "AND (status,is,replied)", REPLIED),
    seek("not replied", "AND (status,isn't,replied)", ["not", REPLIED]),
    seek("high", "AND (priority,is higher than,Normal)", number(RANK, 2)),
    seek("low", "AND (priority,is lower than,Normal)", number(RANK, 0)),
    seek("normal", "AND (priority,is,Normal)", number(RANK, 1)),
    seek("tag", "AND (tag,contains,$label1)", tagged("Important"), back="AND (tag,contains,Important)"),
    seek("not tag", "AND (tag,doesn't contain,own)", lambda dump: ["not", tagged("Blåbær")(dump)], back="AND (tag,doesn't contain,Blåbær)"),
    seek("all of", "AND (status,isn't,read) AND (status,is,flagged)", ["and", UNREAD, number(FLAG, 2)]),
    seek("one of", "OR (status,is,flagged) OR (priority,is higher than,Normal)", ["or", number(FLAG, 2), number(RANK, 2)]),
    seek("two folders", "AND (status,isn't,read)", UNREAD, [ALPHA, BETA]),
    seek("deep folder", "AND (status,isn't,read)", UNREAD, [DEEP]),
    # These folders have no mail. textsearch.py has the cases with mail.
    seek("text", "AND (subject,contains,report)", words(0x10001, 0x0037, "report")),
    seek("text or star", "OR (from,contains,anna) OR (status,is,flagged)", ["or", author(0x10001, "anna"), number(FLAG, 2)], folders=[ALPHA, DEEP]),
    seek("not text", 'AND (subject,doesn\'t contain,"a (b)")', ["not", words(0x10001, 0x0037, "a (b)")]),
    seek("text begins", "AND (subject,begins with,report)", words(0x10002, 0x0037, "report")),
    seek("not author", "AND (from,isn't,anna@example.com)", ["not", author(0x10000, "anna@example.com")]),
    seek("special text", "AND (subject,contains,B\u00f8ger)", issues={"saved-search-kept": 1}),
    seek("text of the mail", "AND (body,contains,report)", issues={"saved-search-kept": 1}),
]

KINDS = {
    # Outlook divides the name of a category at a comma, so it gets a character that looks the same.
    "calendar": {"events": EVENTS, "me": OLGA["mail"], "outcome": "incomplete", "issues": {"category-name-changed": 1, "category-color-approximated": 2}},
    "tasks": {"tasks": TASKS, "issues": {"category-color-approximated": 2}},
    "contacts": {"cards": CARDS, "lists": LISTS, "issues": {"category-name-changed": 1}},
    "searches": {"searches": SEARCHES, "folders": [ALPHA[1:], DEEP[1:], BETA[1:]], "tags": [["own", "Blåbær", "#3333FF"]],
                 "issues": {"unused-categories-omitted": 1}},
}
