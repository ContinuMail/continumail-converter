# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""More families for the fuzzer: what fuzz.py does not make. Same commands, state folder and findings as fuzz.py.

    more.py run|replay|selftest|report ...

| Family | What it varies | What must hold |
| --- | --- | --- |
| meeting | invitations, cancellations and answers | a meeting that Outlook can hold is one, with its time, place, people and ID. Any other is a mail with the calendar file, and the report says so |
| secure | S/MIME and PGP mail, signed and encrypted | the protected bytes are in the PST and come back unchanged, also without kept originals |
| large | many mails, or one large file | nothing is missing, and memory has a limit |
| outlook | values that were changed inside the PST, and mail without the converter's own marks | the export has the new values. It never gives back an original that says something else |
| harm | kinds of damage that fuzz.py does not have | as for "damage" there |
| options | several options at once | each does its own thing and nothing more |
| live | address books and calendars as a running or a crashed Thunderbird leaves them, with a part of the rows in a journal. One of them is then held by another program | every contact and event is there. The one that is held costs only itself |
| repeat | the same profile twice, the same PST twice, and into a folder that is in use | the same values and bytes, and nothing is overwritten |

The expected values come from the case, as in fuzz.py. The parts of a mail that mailgen.py does not know are added to it here.
"""

import base64
import copy
import datetime
import email
import email.policy
import hashlib
import json
import random
import re
import shutil
import sys
from collections import Counter
from pathlib import Path

import fuzz
import gen
import judge
import mailgen
import pipeline
import pimgen
import pstedit
import recur
import tbprofile
import untouched
import tools as programs
from judge import APPOINTMENT, spaces

originals = judge.originals
FAMILIES = {"meeting": 22, "secure": 18, "large": 3, "outlook": 20, "harm": 15, "options": 12, "repeat": 8, "live": 8}
MEETING = "{6ed8da90-450b-101b-98da-00aa003f1305}:"
MARK = "{00020329-0000-0000-c000-000000000046}:ContinuMailMeeting"
ANSWERS = {"ACCEPTED": "Pos", "TENTATIVE": "Tent", "DECLINED": "Neg"}


# --- New parts of a mail ----------------------------------------------------------------------------

def der(tag, *inside):
    data = b"".join(inside)
    size = len(data)
    count = (size.bit_length() + 7) // 8
    return bytes([tag]) + (bytes([size]) if size < 128 else bytes([128 | count]) + size.to_bytes(count, "big")) + data


def cms(kind, seed, size):
    """A message of RFC 5652 that is built right. Nobody has the keys, and nothing here needs them."""
    noise = random.Random(seed).randbytes
    oid = lambda *numbers: der(6, bytes([42, 0x86, 0x48, 0x86, 0xF7, 0x0D, 1, *numbers]))          # 1.2.840.113549.1.*
    number = lambda n: der(2, bytes([n]))
    name = der(0x30, der(0x31, der(0x30, der(6, bytes([0x55, 4, 3])), der(12, b"Example"))))
    if kind == "enveloped":
        receiver = der(0x30, number(0), der(0x30, name, number(5)), der(0x30, oid(1, 1), der(5)), der(4, noise(256)))
        content = der(0x30, oid(7, 1), der(0x30, der(6, bytes([0x60, 0x86, 0x48, 1, 0x65, 3, 4, 1, 0x2A])), der(4, noise(16))), der(0x80, noise(size // 16 * 16 + 16)))
        return der(0x30, oid(7, 3), der(0xA0, der(0x30, number(0), der(0x31, receiver), content)))
    sha256 = der(0x30, der(6, bytes([0x60, 0x86, 0x48, 1, 0x65, 3, 4, 2, 1])))
    signer = der(0x30, number(1), der(0x30, name, number(5)), sha256, der(0x30, oid(1, 1), der(5)), der(4, noise(256)))
    return der(0x30, oid(7, 2), der(0xA0, der(0x30, number(1), der(0x31, sha256), der(0x30, oid(7, 1)), der(0x31, signer))))


def armour(kind, seed, size):
    coded = base64.b64encode(random.Random(seed).randbytes(size)).decode()
    lines = [coded[i:i + 64] for i in range(0, len(coded), 64)]
    return "\r\n".join([f"-----BEGIN PGP {kind}-----", "", *lines, "=aB3d", f"-----END PGP {kind}-----", ""])


def escaped(text):
    return text.replace("\\", "\\\\").replace(";", "\\;").replace(",", "\\,").replace("\n", "\\n")


def folded(line):
    """RFC 5545 3.1: 75 bytes in a line, and no character in two."""
    out, room = [""], 75
    for letter in line:
        if len(out[-1].encode()) + len(letter.encode()) > room:
            out.append(" ")
        out[-1] += letter
    return "\r\n".join(out)


def stamp(seconds):
    return datetime.datetime.fromtimestamp(seconds, datetime.timezone.utc).strftime("%Y%m%dT%H%M%SZ")


def calendar_text(m):
    """The text of a meeting. m: method, uid, start, end, stamp, title, place, organiser, guests, more (lines), sequence"""
    person = lambda name, p: f'{name}{";CN=" + quoted(p["name"]) if p.get("name") else ""}'
    lines = ["BEGIN:VCALENDAR", "PRODID:-//Example Ltd//Calendar 1.0//EN", "VERSION:2.0", f"METHOD:{m['method']}", *m.get("around", []), "BEGIN:VEVENT", f"UID:{m['uid']}", f"DTSTAMP:{stamp(m['stamp'])}",
             f"DTSTART:{stamp(m['start'])}", f"DTEND:{stamp(m['end'])}", f"SUMMARY:{escaped(m['title'])}"]
    if m.get("place"):
        lines.append(f"LOCATION:{escaped(m['place'])}")
    if "sequence" in m:
        lines.append(f"SEQUENCE:{m['sequence']}")
    if m["method"] == "CANCEL":
        lines.append("STATUS:CANCELLED")
    lines.append(person("ORGANIZER", m["organiser"]) + f":mailto:{m['organiser']['mail']}")
    for guest in m["guests"]:
        lines.append(person("ATTENDEE", guest) + f";ROLE={guest.get('role', 'REQ-PARTICIPANT')};PARTSTAT={guest['part']}" + (";RSVP=TRUE" if m["method"] == "REQUEST" else "") + f":mailto:{guest['mail']}")
    lines += [*m.get("more", []), "END:VEVENT", "END:VCALENDAR"]
    return "".join(folded(line) + "\r\n" for line in lines)


def quoted(name):
    return f'"{name}"' if re.search(r"[;:,]", name) else name


def entity(headers, body):
    return "".join(h + "\r\n" for h in headers).encode() + b"\r\n" + body


write_part, state_body = mailgen.Writer.part, mailgen.body_facts


def new_part(self, part):
    kind = part["k"]
    if kind == "calendar":
        data = calendar_text(part["meeting"]).encode()
        how = part.get("cte", "base64")
        how = how if how != "7bit" or data.isascii() else "8bit"
        return [f"Content-Type: text/calendar; charset=utf-8; method={part['meeting']['method']}", f"Content-Transfer-Encoding: {how}"], mailgen.encode(data, how)
    if kind == "cms":
        head = ["Content-Type: application/pkcs7-mime; smime-type=enveloped-data;\r\n name=\"smime.p7m\"", "Content-Transfer-Encoding: base64", "Content-Disposition: attachment; filename=\"smime.p7m\""]
        return head, mailgen.encode(cms("enveloped", part["seed"], part["size"]), "base64")
    if kind == "signed":
        mark = f"sig-{part['seed']}"
        inner = entity(*write_part(self, part["part"]) if part["part"]["k"] != "multi" else self.part(part["part"]))
        if part["how"] == "pgp":
            sign = entity(['Content-Type: application/pgp-signature; name="signature.asc"', "Content-Description: OpenPGP digital signature"], armour("SIGNATURE", part["seed"], 200).encode())
            kind = 'protocol="application/pgp-signature"; micalg=pgp-sha256'
        else:
            sign = entity(['Content-Type: application/pkcs7-signature; name="smime.p7s"', "Content-Transfer-Encoding: base64", 'Content-Disposition: attachment; filename="smime.p7s"'], mailgen.encode(cms("signed", part["seed"], 0), "base64"))
            kind = 'protocol="application/pkcs7-signature"; micalg=sha-256'
        body = f"--{mark}\r\n".encode() + inner + f"\r\n--{mark}\r\n".encode() + sign + f"\r\n--{mark}--\r\n".encode()
        return [f'Content-Type: multipart/signed; {kind};\r\n boundary="{mark}"'], body
    if kind == "pgp":
        mark = f"enc-{part['seed']}"
        secret = armour("MESSAGE", part["seed"], part["size"]).encode()
        body = (f"--{mark}\r\nContent-Type: application/pgp-encrypted\r\nContent-Description: PGP/MIME version identification\r\n\r\nVersion: 1\r\n\r\n--{mark}\r\n"
                'Content-Type: application/octet-stream; name="encrypted.asc"\r\nContent-Description: OpenPGP encrypted message\r\nContent-Disposition: inline; filename="encrypted.asc"\r\n\r\n').encode() + secret + f"\r\n--{mark}--\r\n".encode()
        return [f'Content-Type: multipart/encrypted; protocol="application/pgp-encrypted";\r\n boundary="{mark}"'], body
    return write_part(self, part)


def new_facts(part, lf=False):
    kind, nothing = part["k"], {"plain": None, "html": None, "shown": [], "texts": 0, "files": []}
    if kind == "calendar":
        data = calendar_text(part["meeting"]).encode()
        return {**nothing, "files": [{"name": None, "size": len(data), "sha256": mailgen.sha(data), "type": "text/calendar", "cid": None, "inline": False}]}
    if kind == "signed":
        return {**new_facts(part["part"]), "files": []}              # they are in the protected bytes, which are compared as a whole
    if kind == "cms":
        data = cms("enveloped", part["seed"], part["size"])
        return {**nothing, "files": [{"name": "smime.p7m", "size": len(data), "sha256": mailgen.sha(data), "type": "application/pkcs7-mime", "cid": None, "inline": False}]}
    if kind == "pgp":
        return nothing
    if kind == "multi" and any(p["k"] == "calendar" for p in part["parts"]):       # nobody reads a calendar file as the text
        rest = state_body({**part, "parts": [p for p in part["parts"] if p["k"] != "calendar"]}, lf)
        return {**rest, "files": rest["files"] + [x for p in part["parts"] if p["k"] == "calendar" for x in new_facts(p)["files"]]}
    return state_body(part, lf)


def new_mail_facts(r, attached=False, plain=mailgen.facts):
    f = plain(r, attached)
    body = r["body"]
    for kind in ("signed", "cms", "pgp"):
        if body["k"] == kind:
            head, data = mailgen.Writer(re.sub(r"\W", "", r["id"])).part(body)
            f["secure"] = {"kind": kind, "entity": base64.b64encode(entity(head, data)).decode(), "how": body.get("how")}
            f["features"] = sorted({*f["features"], "secure:" + kind + (":" + body["how"] if "how" in body else "")})
    if body["k"] == "multi":
        for part in body["parts"]:
            if part["k"] == "calendar":
                m = part["meeting"]
                sound(r, m)
                f["meeting"] = {**m, "text": calendar_text(m)}
                f["features"] = sorted({*f["features"], "meeting:" + m["method"], *("meeting-line:" + re.split("[;:]", line)[0] for line in m.get("more", []) + m.get("around", [])), *m.get("odd", []),
                                         *(["meeting-name:semicolon"] if any(";" in p.get("name", "") for p in [m["organiser"], *m["guests"]]) else [])})
                if fits(m):
                    f["files"] = []
    return f


def sound(r, m):
    """A smaller case must still be a meeting of the people of its mail. Otherwise the expected values are wrong."""
    people = {p[1]: p[0] for key in ("from", "to", "cc") for p in r.get(key, [])}
    named = [m["organiser"], *m["guests"]]
    if m["title"] != r["subject"] or not m["guests"] or not r["to"] or len(r["from"]) != 1:
        raise ValueError("not a whole meeting")
    if not m.get("odd") and (set(people) != {p["mail"] for p in named} or any(people[p["mail"]] != p["name"] for p in named)):
        raise ValueError("other people than those of the mail")


# Rules that are one pattern of Outlook: how many dates, and the days between them.
SERIES = {"RRULE:FREQ=WEEKLY;COUNT=5": (5, 7), "RRULE:FREQ=DAILY;INTERVAL=2;COUNT=4": (4, 2), "RRULE:FREQ=WEEKLY;INTERVAL=3;COUNT=3": (3, 21)}


def fits(m):
    """Whether CONVERSION-FIDELITY.md promises a meeting: the people of the mail, and nothing that Outlook has no place for. A series of one pattern and one date of a series have one."""
    return not (m.get("around") or m.get("odd") or any(line not in SERIES and not line.startswith("RECURRENCE-ID") for line in m.get("more", [])))


walk_features = mailgen.features


def new_features(r):
    body = r["body"]
    kinds = ("calendar", "signed", "cms", "pgp")
    if body["k"] == "signed":
        return walk_features({**r, "body": {"k": "multi", "sub": "signed", "parts": [body["part"]]}})
    if body["k"] in kinds:
        return walk_features({**r, "body": {"k": "multi", "sub": body["k"], "parts": []}})
    if body["k"] == "multi" and any(p["k"] in kinds for p in body["parts"]):
        return walk_features({**r, "body": {**body, "parts": [p for p in body["parts"] if p["k"] not in kinds]}})
    return walk_features(r)


# --- The cases ------------------------------------------------------------------------------------------

class Maker(gen.Maker):
    def simple(self, body=None):
        r = self.mail(1)                    # depth 1: no marks of its own
        r["state"] = self.state()
        r["inline"] = True
        r.pop("lower", None)
        r["body"] = body or self.plain()
        return r

    def meeting(self):
        r = self.simple()
        for key in ("sender", "cc", "bcc", "replyto", "extra"):
            r.pop(key, None)
        method = self.pick(["REQUEST", "REQUEST", "CANCEL", "REPLY"])
        clean = lambda name: name.replace('"', "'") or "Someone"
        author = {"name": clean(r["from"][0][0]), "mail": r["from"][0][1]}
        r["from"] = [[author["name"], author["mail"]]]
        names = ["Bo Example", "Åse Ørsted", "Li Wei 李伟", "Smith; Jones", "Kim K."]
        others = [{"name": n, "mail": f"guest{i}@example.org"} for i, n in enumerate(self.r.sample(names, self.r.randint(1, 3)))]
        if method == "REPLY":
            others = others[:1]
        for i, p in enumerate(others):
            p["role"] = "REQ-PARTICIPANT" if i == 0 or self.chance(0.7) else "OPT-PARTICIPANT"
        # Outlook shows who may stay away as a copy, so only a mail with these people in Cc says the same.
        r["to"] = [[p["name"], p["mail"]] for p in others if p["role"][0] == "R"]
        if copies := [[p["name"], p["mail"]] for p in others if p["role"][0] == "O"]:
            r["cc"] = copies
        start = self.r.randint(1_760_000_000, 1_900_000_000) // 900 * 900
        # The text shows the title as the subject does, so it has no spaces that a header cannot hold.
        r["subject"] = spaces(r["subject"])[:200].strip()
        r.pop("subjectform", None)
        m = {"method": method, "uid": f"{r['id']}-{self.r.randrange(10**9)}@example.com", "start": start, "end": start + self.pick([900, 1800, 3600, 5400, 86400 + 3600]), "stamp": start - 86400 * self.r.randint(1, 30),
             "title": r["subject"], "sequence": self.pick([0, 0, 1, 4]), "organiser": others[0] if method == "REPLY" else author,
             "guests": [{**author, "part": self.pick(list(ANSWERS))}] if method == "REPLY" else [{**p, "part": "NEEDS-ACTION"} for p in others]}
        if self.chance(0.7):
            m["place"] = self.pick(["Room 1", "Mødelokale Æ, 2. sal", "https://meet.example.com/a?b=1;c=2", "A\\B"])
        choice = self.r.random()
        if choice < 0.35:
            m["more"] = [self.pick([*SERIES, "RRULE:FREQ=HOURLY;COUNT=3", "GEO:55.0;12.0", "ATTACH:https://example.com/agenda.pdf", "COMMENT:see you", "X-OTHER-PROGRAM:1", "RECURRENCE-ID:20300101T100000Z", "PRIORITY:1",
                                    "CATEGORIES:Work", "CLASS:PRIVATE", "URL:https://example.com/m", "CONTACT:Someone", "RESOURCES:Projector", "RDATE:20300101T100000Z", "DESCRIPTION:not in the mail"])]
        elif choice < 0.42:
            m["odd"] = ["meeting-people:other"]
            m["guests" if method != "REPLY" else "organiser"] = [*m["guests"], {"name": "Not There", "mail": "hidden@example.net", "part": "NEEDS-ACTION"}] if method != "REPLY" else {"name": "Not There", "mail": "hidden@example.net"}
        text = self.plain()
        text.pop("flowed", None)
        r["body"] = {"k": "multi", "sub": "alternative", "parts": [text, {"k": "calendar", "meeting": m, "cte": self.pick(["7bit", "base64", "quoted-printable"])}]}
        return r

    def secure(self):
        seed, choice = self.r.randrange(1 << 30), self.r.random()
        if choice < 0.6:
            part = self.pick([self.plain, self.html, lambda: self.multi("alternative", self.plain(), self.html()), lambda: self.multi("mixed", self.plain(), self.file())])()
            return self.simple({"k": "signed", "how": self.pick(["smime", "pgp"]), "seed": seed, "part": part})
        return self.simple({"k": "cms" if choice < 0.8 else "pgp", "seed": seed, "size": self.pick([40, 3000, 9000, 70000])})


def one_folder(m, mails, *more):
    folders = [{"path": ["Inbox"], "mails": mails}, *({"path": [name], "mails": inside} for name, inside in more)]
    return [{"id": "account1", "type": "none", "host": "Local Folders", "folders": folders}]


EDITS = ["read", "read", "importance", "sensitivity", "subject", "subject", "text", "text", "sent", "file", "file", "no-original", "no-original", "no-star"]
HARMS = {"box": ["swap", "nul", "bom", "append", "lf", "from-lines"], "msf": ["gone", "empty", "folder", "other", "append", "nul"], "settings": ["append", "nul", "bom", "swap", "lf"],
         "base": ["empty", "gone", "folder", "append", "wal", "swap", "nul"], "list": ["gone", "empty", "append", "nul", "bom"]}


def make(seed, family=None):
    if family is None:
        family = random.Random(f"more/{seed}").choices(list(FAMILIES), list(FAMILIES.values()))[0]
    m = Maker(seed, family)
    m.tags = m.r.sample(gen.TAGS, m.r.randint(0, 5))
    case = {"generator": gen.VERSION, "seed": seed, "family": family, "options": {}, "tags": m.tags}
    if family in ("meeting", "secure"):
        case["accounts"] = one_folder(m, [getattr(m, family)() if m.chance(0.8) else m.simple() for _ in range(m.r.randint(1, 5))])
        if m.chance(0.5):
            case["options"]["keepOriginals"] = False
        case["second"] = m.chance(0.3)
    elif family == "large":
        case["accounts"] = one_folder(m, [m.simple()])
        case["many"] = {"mails": m.r.randint(700, 2500)} if m.chance(0.6) else {"file": m.r.randint(15, 45) << 20}
        case["oneWay"] = m.chance(0.3)
    elif family == "outlook":
        mails = []
        for _ in range(m.r.randint(2, 5)):
            parts = [m.plain(), *(m.file() for _ in range(m.r.randint(0, 2)))]
            r = m.simple(m.multi("mixed", *parts) if len(parts) > 1 else parts[0])
            r.setdefault("date", {"s": 1767604500, "z": 60})
            r["date"].pop("f", None)
            r["state"].pop("deleted", None)
            mails.append(r)
        case["accounts"] = one_folder(m, mails)
        case["edits"] = [{"mail": r["id"], "op": m.pick(EDITS), "seed": m.r.randrange(1 << 20)} for r in m.r.sample(mails, m.r.randint(1, len(mails)))]
        if m.chance(0.3):
            case["options"]["keepOriginals"] = False
        case["oneWay"] = True
    elif family == "options":
        case["accounts"] = m.accounts(m.r.randint(2, 6), 5)
        m.pim(case, 3)
        m.search(case)
        case["options"] = {k: v for k, v in (("dropExpunged", True), ("junkHandling", "Folder"), ("keepOriginals", False), ("includeAllCategories", True), ("includeSavedSearches", False), ("includeToDoBar", False)) if m.chance(0.5)}
        case["template"] = True
        case["flags"] = [flag for flag in ("--no-contacts", "--no-tasks", "--no-appointments", "--no-saved-searches", "--no-todo-bar") if m.chance(0.4)]
        case["exportFlags"] = [flag for flag in ("--skip-empty", "--no-follow-up-calendar", "--no-contact-values-in-notes") if m.chance(0.4)]
    elif family == "live":
        case["accounts"] = one_folder(m, [m.simple()])
        m.pim(case, 4)
        case["live"] = {file: m.pick(untouched.STATES) for file in [*(b["file"] for b in case["books"]), "local.sqlite"]}
        case["held"] = m.pick(list(case["live"]))
        case["oneWay"] = True
    elif family == "repeat":
        case["accounts"] = m.accounts(m.r.randint(1, 4), 4)
        m.pim(case, 3)
        case["oneWay"] = True
    else:
        case["accounts"] = m.accounts(m.r.randint(2, 4), 5)
        m.pim(case, 4)
        m.search(case)
        case["harm"] = harm_plan(m, case)
    return case


def harm_plan(m, case):
    boxes, indexes = [], []
    for account in case["accounts"]:
        for folder in account["folders"]:
            name = tbprofile.file_name(folder["path"][-1])
            if folder["mails"] and folder.get("store") != "maildir":
                boxes.append(name)
            indexes.append(name + ".msf")
    places = [("box", b) for b in boxes] * 2 + [("msf", i) for i in indexes] + [("settings", "prefs.js"), ("list", "virtualFolders.dat")] + [("base", b["file"]) for b in case.get("books", [])] + ([("base", "local.sqlite")] if case.get("calendars") else [])
    plan = []
    for kind, name in m.r.sample(places, min(len(places), m.r.randint(1, 2))):
        plan.append({"file": name, "op": m.pick(HARMS[kind]), "at": round(m.r.random(), 6), "size": m.pick([1, 16, 512, 4096]), "seed": m.r.randrange(1 << 30)})
    return plan


# --- Damage --------------------------------------------------------------------------------------------

plain_damage = tbprofile.damage


def damage(case, root):
    for file, state in case.get("live", {}).items():        # this is no damage: every row is there
        for path in root.rglob(file):
            untouched.leave(path, state)
    done = plain_damage(case, root)
    files = sorted(p for p in root.rglob("*") if p.is_file())
    for change in case.get("harm", []):
        path = next((p for p in files if p.name == change["file"] and p.is_file()), None)
        if path is None:
            continue
        data, op, size = path.read_bytes(), change["op"], change["size"]
        rng, at = random.Random(change["seed"]), int(change["at"] * len(data))
        if op == "gone":
            path.unlink()
        elif op == "folder":
            path.unlink()
            path.mkdir()
        elif op == "wal":                     # a journal of another database, as after a restored backup
            path.with_name(path.name + "-wal").write_bytes(b"\x37\x7f\x06\x82" + rng.randbytes(4096 + 52))
        else:
            if op == "other":
                other = [p for p in files if p.suffix == ".msf" and p != path and p.is_file()]
                new = rng.choice(other).read_bytes() if other else b""
                at = 0
            elif op == "empty":
                new, at = b"", 0
            elif op == "append":
                new, at = data + rng.randbytes(size), len(data)
            elif op == "bom":
                new, at = b"\xef\xbb\xbf" + data, 0
            elif op == "nul":
                new = data[:at] + bytes(size) + data[at:]
            elif op == "lf":                  # copied by a program that changes line ends, but only the rest of the file
                new = data[:at] + data[at:].replace(b"\r\n", b"\n")
            elif op == "from-lines":          # lines that nobody quoted
                new = data[:at] + b"\r\nFrom here on it is text\r\nFrom\r\n" + data[at:]
            else:                             # two pieces of the disk in the wrong order
                size = min(size, len(data) // 3)
                at = min(at, len(data) - 2 * size)
                new = data[:at] + data[at + size:at + 2 * size] + data[at:at + size] + data[at + 2 * size:]
            path.write_bytes(new)
        done.append({"file": str(path.relative_to(root)).replace("\\", "/"), "op": op, "at": 0 if op in ("gone", "folder", "wal") else at, "size": size, "moved": True})
    return done


# --- The judge -------------------------------------------------------------------------------------------

class Judge(judge.Judge):
    skip_empty = False

    def mail(self, f, message, prefix="mail"):
        super().mail(f, message, prefix)
        p, kind = message["props"], message["class"] or ""
        if "meeting" in f:
            self.meeting(f, f["meeting"], message, p, kind)
        elif "secure" in f:
            self.secure(f, f["secure"], message, kind)
        elif prefix == "mail":
            self.same("mail.class", "IPM.Note", kind, f)

    def meeting(self, f, m, message, p, kind):
        if not fits(m):
            self.same("meeting.stays-mail", "IPM.Note", kind, f, change="is-meeting")
            self.same("meeting.named", True, self.codes["meeting-mail-changed"] > 0, f, change="not-reported")
            return
        wanted = {"REQUEST": "Request", "CANCEL": "Canceled"}.get(m["method"]) or "Resp." + ANSWERS[m["guests"][0]["part"]]
        self.same("meeting.class", "IPM.Schedule.Meeting." + wanted, kind, f)
        if not kind.startswith("IPM.Schedule.Meeting."):
            return                              # it has none of these values then
        for name, tag, seconds in (("start", "0x820D", m["start"]), ("end", "0x820E", m["end"])):
            self.same("meeting." + name, mailgen.filetime(seconds), p.get(APPOINTMENT + tag), f)
        count, days = next((SERIES[line] for line in m.get("more", []) if line in SERIES), (1, 0))
        dates = [[pimgen.ft(recur.EPOCH + datetime.timedelta(seconds=m[end], days=i * days)) for end in ("start", "end")] for i in range(count)]
        self.same("meeting.dates", dates, [[start, end] for start, end, _ in self.dates_of(message, f)], f, change="other-dates")
        # One date of a series says which one it replaces, in the value for it and in the ID.  [MS-OXOCAL] 2.2.1.27 and 2.2.10.1.5
        which = next((datetime.datetime.strptime(line.split(":")[1], "%Y%m%dT%H%M%SZ") for line in m.get("more", []) if line.startswith("RECURRENCE-ID")), None)
        self.same("meeting.replaces", which and pimgen.ft(which), p.get(APPOINTMENT + "0x8228"), f)
        self.same("meeting.place", m.get("place") or None, p.get(APPOINTMENT + "0x8208") or None, f)
        self.same("meeting.sequence", m.get("sequence", 0), p.get(APPOINTMENT + "0x8201", 0), f)
        identity = base64.b64decode((p.get(MEETING + "0x0003") or {}).get("base64", ""))
        self.same("meeting.id", True, identity.endswith(b"vCal-Uid\x01\0\0\0" + m["uid"].encode() + b"\0"), f, change="other-id")       # [MS-OXCICAL] 2.1.3.1.1.20.26
        self.same("meeting.id", bytes([which.year >> 8, which.year & 255, which.month, which.day]) if which else bytes(4), identity[16:20], f, change="other-date")
        self.same("meeting.stamp", mailgen.filetime(m["stamp"]), p.get(MEETING + ("0x0001" if m["method"] == "REPLY" else "0x001A")), f)     # [MS-OXCICAL] 2.1.3.1.1.20.9

    def secure(self, f, s, message, kind):
        whole = b"MIME-Version: 1.0\r\n" + base64.b64decode(s["entity"])        # Outlook 16 has this line in front too. The signature is over what follows it.
        files = message["attachments"]
        if s["kind"] == "signed":
            self.same("secure.class", "IPM.Note.SMIME.MultipartSigned", kind, f)
            self.same("secure.bytes", [[len(whole), mailgen.sha(whole)]], [[a["size"], a["sha256"]] for a in files], f, change="differs")
        elif s["kind"] == "cms":
            self.same("secure.class", "IPM.Note.SMIME", kind, f)

    def files(self, f, message, prefix):
        if f.get("secure", {}).get("kind") in ("signed", "pgp"):
            return                              # compared as a whole
        super().files(f, message, prefix)

    def returned(self, written, found, *rest):
        if self.skip_empty:                     # a folder may be missing when every mail of it is gone or somewhere else
            gone, junk = not rest[2], rest[1]
            full = {tuple(m["folder"]) for m in written if not (gone and (m["state"] or {}).get("deleted")) and not (junk and (m["state"] or {}).get("junk"))}
            written = [m for m in written if tuple(m["folder"]) in full or tuple(m["folder"]) in found]
        super().returned(written, found, *rest)

    def second_pst(self, first, second, exact):
        if not exact:                           # The mark is a digest that has the header fields in it, and those are new ones then.
            first, second = copy.deepcopy(first), copy.deepcopy(second)
            for m in first + second:
                m["props"].pop(MARK, None)
        super().second_pst(first, second, exact)

    def rebuilt(self, f, raw, source):
        if "secure" in f:
            text = re.sub(rb"\r?\n", b"\r\n", raw)
            head, body = text.split(b"\r\n\r\n", 1)
            _, wanted = base64.b64decode(f["secure"]["entity"]).split(b"\r\n\r\n", 1)
            self.same("rebuilt.protected", wanted.rstrip(), body.rstrip(), f, change="differs")
            return
        if "meeting" in f:
            parsed = email.message_from_bytes(raw, policy=email.policy.default)
            found = [part.get_payload(decode=True) for part in parsed.walk() if part.get_content_type() == "text/calendar"]
            clean = lambda data: re.sub(rb"\r?\n", b"\n", data).rstrip()
            self.same("rebuilt.calendar", [clean(f["meeting"]["text"].encode())], [clean(data) for data in found], f, change="differs")
            f = {**f, "files": [x for x in f["files"] if x.get("type") != "text/calendar"]}
            raw_files = Counter(mailgen.sha(d) for d in found)
            if raw_files:                       # looked at above
                return
        super().rebuilt(f, raw, source)


plain_reasons, plain_options = pipeline.reasons, pipeline.options_of


def options_of(case, written, profile):
    source, config = plain_options(case, written, profile)
    more = {k: v for k, v in case["options"].items() if k in ("includeAllCategories", "includeSavedSearches", "includeToDoBar")}
    return source, {"outputs": [{"name": "case"}], **(config or {}), **more} if more else config



def reasons(case, written):
    may = plain_reasons(case, written)
    if case["options"].get("includeAllCategories"):
        may |= {"category-color-approximated", "category-name-unverified"}
    for m in written.mails:
        f = m["facts"]
        if "meeting" in f and not fits(f["meeting"]):
            may.add("meeting-mail-changed")
        if f.get("secure", {}).get("kind") == "pgp":
            may.add("protected-mail-changed")
    return may


# --- One case -------------------------------------------------------------------------------------------

class Case(pipeline.Case):
    def __init__(self, case, work, tools):
        if case.get("flags") or case.get("exportFlags"):
            tools = copy.copy(tools)
            tools.more = {"convert": case.get("flags", []), "export": case.get("exportFlags", [])}
        super().__init__(expanded(case), work, tools)
        self.judge = Judge()
        self.judge.skip_empty = "--skip-empty" in case.get("exportFlags", [])

    def steps(self):
        super().steps()
        if "held" in self.case:
            self.held(self.case["held"])
        if not hasattr(self, "dumped"):
            return
        pst = next(iter(sorted((self.work / "convert").rglob("*.pst"))))
        if "edits" in self.case:
            self.edited(pst)
        if self.case["family"] == "repeat":
            self.repeated(pst)

    def held(self, name):
        """A database that nobody can open costs only itself: the run ends, every mail is there, and the report is not silent."""
        for path in (self.work / "profile").rglob(name):
            j = Judge()
            with untouched.held(path):
                looked = self.tools.discover(self.work / "held-discover", self.work / "profile")
                run, report, psts = self.tools.convert(self.work / "held", self.work / "profile")
            if untouched.ended(j, looked, "held.discover", (0,)) and j.run(run, report, psts, "held"):
                dump, _ = self.tools.dump(psts[0], self.work / "held-dump")
                found = sum(judge.is_mail(m) for m in dump["messages"]) if dump else None
                j.same("held.mail", len(self.written.mails), found, {}, change="fewer")
                codes = {"calendar-store-read-failed", "profile-calendar-store-read-failed"} if name == "local.sqlite" else {"address-book-read-failed"}      # outcome.ts
                j.same("held.named", [True, True], [any(i["code"] in codes for i in run.final.get("issues", [])), run.code != 0], {}, change="not-reported")
            self.judge.findings += j.findings
            self.judge.passed.update(j.passed)

    def values(self, case, written, harm, dump, plain):
        flags = case.get("flags", [])
        for flag, names in (("--no-contacts", ("contacts", "groups")), ("--no-tasks", ("tasks",)), ("--no-appointments", ("events",))):
            if flag in flags:
                for name in names:
                    setattr(written, name, [])
        super().values(case, written, harm, dump, plain)

    def lines(self, harm, found):
        for h in harm:                          # the mark is no text, and the "From " line behind it is none either
            path = self.work / "profile" / h["file"]
            if h["op"] == "bom" and path.is_file():
                path.write_bytes(path.read_bytes().removeprefix(b"\xef\xbb\xbf"))
        super().lines(harm, found)

    def searches(self, out):
        if "--no-saved-searches" in self.case.get("flags", []) or self.case["options"].get("includeSavedSearches") is False:
            top = out / "Mail" / "ContinuMail"
            found = [p.name for p in top.rglob("*.msf") if pipeline.index_value(p.read_bytes().decode("latin-1"), "searchFolderUri")]
            self.judge.same("options.searches", [], found, {"id": "", "features": ["search"]}, change="made-anyway", kind="extra")
            return
        # A search cannot come back when it asks for a folder that was left out, or for a tag that has no name (CONVERSION-FIDELITY.md). A report must say so.
        here, named = pipeline.read_export(out), {key for key, *_ in self.case.get("tags", [])} | {f"$label{n}" for n in range(1, 6)}      # Thunderbird names these itself
        whole = [s for s in self.written.searches if (not self.judge.skip_empty or all(tuple(path) in here for path in s["scope"]))
                 and all(tag in named for tag in re.findall(r"\(tag,contains,([^)]*)\)", s["terms"]))]
        if len(whole) < len(self.written.searches):
            report = json.loads(next(self.work.glob("export/*export-report.json")).read_text("utf-8-sig"))
            self.judge.same("search.named", True, any(i["code"] == "saved-search-changed" for i in report["issues"]) or self.judge.codes["saved-search-not-restorable"] > 0, {"id": "", "features": ["search"]}, change="not-reported")
        self.written.searches = whole
        super().searches(out)

    # Values that were changed in the PST

    def edited(self, pst):
        j, copy_of = self.judge, self.work / "edited.pst"
        file = pstedit.Pst(pst)
        mails = {}
        for message in file.messages():
            if 0x0065 in message.records:
                mails[message.content(0x0065).decode("utf-16-le").split("@")[0]] = message
        wanted = {m["facts"]["id"]: {"facts": copy.deepcopy(m["facts"]), "state": dict(m["state"] or {}), "exact": self.case["options"].get("keepOriginals", True)} for m in self.written.mails}
        for edit in self.case["edits"]:
            if edit["mail"] in wanted and edit["mail"] in mails:
                done = change(edit, mails[edit["mail"]], wanted[edit["mail"]])
                (j.passed if done else j.not_run)["edit." + edit["op"]] += 1
        file.save(copy_of)
        dump, plain = self.tools.dump(copy_of, self.work / "dump-edited")
        if not j.reader(dump, plain):           # the editor made a file that nobody can read
            return
        run, out = self.tools.export(copy_of, self.work / "export-edited")
        self.measured("export", run)
        if not j.run(run, None if out is None else {"issues": run.final.get("issues", []), "outcome": run.final.get("outcome")}, [out], "export"):
            return
        found = pipeline.read_export(out)
        for folder in {tuple(m["folder"]) for m in self.written.mails}:
            mine, back = [m for m in self.written.mails if tuple(m["folder"]) == folder], found.get(folder, [])
            j.same("edited.count", len(mine), len(back), {"id": "/".join(folder)}, change="fewer" if len(back) < len(mine) else "more")
            if len(mine) != len(back):
                continue
            for mail, raw in zip(mine, back):
                want = wanted[mail["facts"]["id"]]
                f = want["facts"]
                j.returned_state(f, {**mail, "state": want["state"]}, raw)
                if want["exact"]:
                    whole = originals.without_state(mail["raw"])
                    j.same("edited.bytes", whole + (b"" if whole.endswith(b"\n") else b"\r\n"), originals.without_state(raw), f, change="differs")
                else:
                    self.told(f, raw)

    def told(self, f, raw):
        """What an exported mail says, by Python's own parser."""
        j = self.judge
        j.rebuilt(f, raw, b"")
        mail = email.message_from_bytes(re.sub(rb"\r?\n", b"\r\n", raw), policy=email.policy.default)
        level = {"1": 2, "2": 2, "4": 0, "5": 0}.get((mail["x-priority"] or "").strip()[:1], {"high": 2, "low": 0}.get((mail["importance"] or "").strip().lower(), 1))
        j.same("edited.importance", f["importance"], level, f)
        secret = {"personal": 1, "private": 2, "company-confidential": 3}.get((mail["sensitivity"] or "").strip().lower(), 0)
        j.same("edited.sensitivity", f["sensitivity"], secret, f)
        if f["texts"] == 1 and f["plain"] is not None:
            part = mail.get_body(("plain",))
            text = part.get_payload(decode=True).decode(part.get_content_charset() or "ascii", "replace") if part else None
            if part is not None and part.get_param("delsp") is None and part.get_param("format") is None:
                j.same("edited.text", judge.lines(f["plain"]), judge.lines(text), f)

    # The same again

    def repeated(self, pst):
        j, again = self.judge, self.work / "again"
        profile = self.work / "profile"
        source, config = options_of(self.case, self.written, profile)
        run, report, psts = self.tools.convert(again, source, config)
        if not j.run(run, report, psts, "again") or len(psts) != 1:
            return
        dump, plain = self.tools.dump(psts[0], self.work / "dump-again")
        if j.reader(dump, plain):
            first, second = self.dumped[0]["messages"], dump["messages"]
            j.same("again.count", len(first), len(second), {"id": ""}, change="other-number")
            for a, b in zip(first, second):
                is_mail = judge.is_mail(a)
                changed = sorted(d for d in originals.differences(a, b) if d.split(":")[-1] not in CHANCE and (is_mail or d not in CHANCE_OF_CONTACT))
                j.same("again.values", [], changed, {"id": judge.token_of(a["props"]), "features": []}, change=",".join(re.sub(r"file\d+", "file", c) for c in changed)[:120], kind="round-trip")
        exports = []
        for name in ("one", "two"):
            run, out = self.tools.export(pst, self.work / f"export-{name}")
            if out is None:
                j.find("crash", "again.export", "no-output", actual=run.final)
                return
            exports.append(pipeline.read_export(out))
        j.same("again.exported", True, any(exports[0].values()) or not self.written.mails, {"id": ""}, change="nothing")
        j.same("again.export", exports[0], exports[1], {"id": ""}, change="differs", kind="round-trip")
        # A folder that has the first result already
        before = hashlib.sha256(pst.read_bytes()).hexdigest()
        self.into(profile, pst)
        j.same("again.not-overwritten", before, hashlib.sha256(pst.read_bytes()).hexdigest() if pst.is_file() else "gone", {"id": ""}, change="overwritten")


    def into(self, profile, pst):
        programs.execute([*self.tools.cli, "convert", "--profile", str(profile), "--output", str(pst.parent)], self.work / "over", self.tools.timeout)


CONTACT = "{00062004-0000-0000-c000-000000000046}:"
CHANCE_OF_CONTACT = {"0x0039", CONTACT + "0x804C", CONTACT + "0x8055"}       # the time of the conversion, and members by the ID of the store with its checksum
CHANCE = {*originals.VOLATILE, *originals.SIZES, "0x0FF9", "0x0FF6"}


def change(edit, message, want):
    """One value of a mail in the PST, as Outlook would leave it. False when this mail has no such value."""
    f, op, rng, has = want["facts"], edit["op"], random.Random(edit["seed"]), message.records
    if op == "read":
        flags = message.record(0x0E07)[2]
        message.number(0x0E07, flags ^ 1)
        want["state"]["read"] = 1 - (flags & 1)
        return True                             # the original stays: only the mark is another one
    if op == "no-star":
        if 0x1090 not in has or not want["state"].get("star"):
            return False
        message.number(0x1090, 0)
        want["state"]["star"] = 0
        return True
    if op in ("importance", "sensitivity"):
        tag, choices = (0x0017, (0, 1, 2)) if op == "importance" else (0x0036, (0, 1, 2, 3))
        if tag not in has:
            return False
        new = rng.choice([c for c in choices if c != message.record(tag)[2]])
        message.number(tag, new)
        f[op] = new
    elif op == "subject":
        word = f["subject"]
        if len(word) > 200 or not word.isascii() or not word[-1:].isalpha():
            return False
        new = word[:-1] + ("q" if word[-1] != "q" else "z")
        for tag in (0x0037, 0x0E1D, 0x0070):
            if tag in has and message.content(tag).endswith(word[-1].encode("utf-16-le")):
                message.content(tag, message.content(tag)[:-2] + new[-1].encode("utf-16-le"))
        f["subject"] = new
    elif op == "text":
        if f["html"] or f["texts"] != 1 or not f["plain"] or 0x1000 not in has or 0x1013 in has or 0x1009 in has:
            return False
        data = message.content(0x1000).decode("utf-16-le", "surrogatepass")
        at = next((i for i, c in enumerate(data) if c.isascii() and c.islower()), None)
        if at is None:
            return False
        letter = "q" if data[at] != "q" else "z"
        message.content(0x1000, (data[:at] + letter + data[at + 1:]).encode("utf-16-le", "surrogatepass"))
        place = next(i for i, c in enumerate(f["plain"]) if c.isascii() and c.islower())
        f["plain"] = f["plain"][:place] + letter + f["plain"][place + 1:]
    elif op == "sent":
        if not f["sent"] or 0x0039 not in has:
            return False
        new = int(f["sent"][0]) + 36_000_000_000
        message.content(0x0039, new.to_bytes(8, "little"))
        f["sent"] = [str(new)]
    elif op == "file":
        files = [(i, x) for i, x in enumerate(message.files()) if 0x3701 in x.records and x.record(0x3705)[2] == 1 and x.content(0x3701)]
        if not files:
            return False
        number, file = rng.choice(files)
        data = file.content(0x3701)
        at = rng.randrange(len(data))
        data = data[:at] + bytes([data[at] ^ 1]) + data[at + 1:]
        file.content(0x3701, data)
        f["files"][number] = {**f["files"][number], "sha256": mailgen.sha(data)}
    elif op == "no-original":
        for tag in (0x6610, 0x007D):            # Outlook writes neither for a mail of its own
            if tag in has:
                message.drop(tag)
    want["exact"] = False
    return True


def expanded(case):
    """"many" stands for more mails than a case should list, or for one large file."""
    many = case.get("many")
    if not many:
        return case
    case = copy.deepcopy(case)
    folder = case["accounts"][0]["folders"][0]
    r = random.Random(case["seed"])
    text = lambda n: {"k": "text", "sub": "plain", "text": [f"mail number {n}", "word " * r.randint(1, 400)], "cs": "utf-8", "cte": "8bit"}
    for n in range(many.get("mails", 0)):
        body = text(n)
        if n % 9 == 0:
            body = {"k": "multi", "sub": "mixed", "parts": [body, {"k": "file", "name": f"{n}.bin", "data": {"seed": n, "size": r.randint(0, 20000)}}]}
        folder["mails"].append({"id": f"n{n}x", "msgid": f"<n{n}x@example.com>", "from": [["", f"n{n}x@example.com"]], "to": [["", "bo@example.org"]], "subject": f"n{n}x number", "date": {"s": 1_600_000_000 + n * 977, "z": 0},
                                "inline": True, "state": {"read": n % 2}, "body": body})
    if many.get("file"):
        folder["mails"].append({"id": "n0x", "msgid": "<n0x@example.com>", "from": [["", "n0x@example.com"]], "to": [["", "bo@example.org"]], "subject": "n0x large", "date": {"s": 1_600_000_000, "z": 0}, "inline": True, "state": {},
                                "body": {"k": "multi", "sub": "mixed", "parts": [text(0), {"k": "file", "name": "large.bin", "data": {"seed": 1, "size": many["file"]}}]}})
    return case


# --- Proof that a fault is seen ------------------------------------------------------------------------

class Meddler:
    """The programs, with one fault in what they give back."""

    def __init__(self, tools, name, touch):
        self.tools, self.name, self.touch = tools, name, touch

    def __getattr__(self, name):
        return getattr(self.tools, name)

    def dump(self, pst, work):
        dump, plain = self.tools.dump(pst, work)
        if work.name == self.name:
            self.touch(dump)
        return dump, plain

    def export(self, pst, work):
        if work.name == self.name:
            pst = self.touch(pst)
        return self.tools.export(pst, work)


def selftest(tools, work):
    text = {"k": "text", "sub": "plain", "text": ["one", "two"], "cs": "utf-8", "cte": "8bit"}

    def mail(token, body=text, **more):
        return {"id": token, "msgid": f"<{token}@example.com>", "from": [["Anna Example", f"{token}@example.com"]], "to": [["Bo Example", "bo@example.org"]], "subject": f"{token} plan", "date": {"s": 1767604500, "z": 60}, "inline": True,
                "state": {"read": 1}, "body": body, **more}

    def case(family, mails, **more):
        return {"generator": gen.VERSION, "seed": 1, "family": family, "options": {}, "tags": [], "accounts": one_folder(None, mails), **more}
    invitation = {"method": "REQUEST", "uid": "u1@example.com", "start": 1893492000, "end": 1893495600, "stamp": 1767604500, "title": "m1x plan", "place": "Room", "sequence": 0,
                  "organiser": {"name": "Anna Example", "mail": "m1x@example.com"}, "guests": [{"name": "Bo Example", "mail": "bo@example.org", "part": "NEEDS-ACTION"}]}
    invite = lambda **more: {"k": "multi", "sub": "alternative", "parts": [text, {"k": "calendar", "cte": "7bit", "meeting": {**invitation, **more}}]}
    file = {"k": "multi", "sub": "mixed", "parts": [text, {"k": "file", "name": "a.bin", "data": {"seed": 1, "size": 500}}]}
    signed = {"k": "signed", "how": "smime", "seed": 5, "part": text}
    card = [{"key": "pab", "file": "abook.sqlite", "name": "Personal Address Book", "cards": [{"id": "k1x", "fn": "Kim k1x", "n": ["k1x", "Kim", "", "", ""], "mails": ["k1x@example.com"], "modified": 1767604500}]}]

    def value(token, key, new):
        def touch(dump):
            next(m for m in dump["messages"] if token in str(m["props"].get("0x0037")))["props"][key] = new
        return touch

    def first(change):
        return lambda dump: change(dump["messages"][0])

    def unedited(pst):
        return next(iter(sorted((pst.parent / "convert").rglob("*.pst"))))
    edits = lambda *ops: [{"mail": f"m{i + 1}x", "op": op, "seed": 3} for i, op in enumerate(ops)]
    faults = [
        ("a meeting", case("meeting", [mail("m1x", invite())]), [("one hour later", "dump", value("m1x", APPOINTMENT + "0x820D", mailgen.filetime(1893495600)), "meeting.start"), ("another ID", "dump", value("m1x", MEETING + "0x0003", {"base64": ""}), "meeting.id"),
                                                                 ("an ordinary mail", "dump", first(lambda m: m.update({"class": "IPM.Note"})), "meeting.class")]),
        ("a meeting with more in it", case("meeting", [mail("m1x", invite(more=["GEO:1.0;2.0"]))]), [("made a meeting all the same", "dump", first(lambda m: m.update({"class": "IPM.Schedule.Meeting.Request"})), "meeting.stays-mail")]),
        ("a series", case("meeting", [mail("m1x", invite(more=["RRULE:FREQ=WEEKLY;COUNT=5"]))]), [("only its first date", "dump", lambda d: d["messages"][0]["props"].pop(APPOINTMENT + "0x8216"), "meeting.dates")]),
        ("one date of a series", case("meeting", [mail("m1x", invite(more=["RECURRENCE-ID:20300101T100000Z"]))]), [("another date", "dump", value("m1x", APPOINTMENT + "0x8228", "1"), "meeting.replaces")]),
        ("several authors", case("meeting", [mail("m1x", **{"from": [["Anna Example", "m1x@example.com"], ["Cy Example", "cy@example.org"]]})], options={"keepOriginals": False}),
         [("nobody to answer", "dump", lambda d: d["messages"][0]["props"].pop("0x004F"), "mail.replyto")]),
        ("a signed mail", case("secure", [mail("m1x", signed)]), [("one byte in it", "dump", first(lambda m: m["attachments"][0].update(sha256="0" * 64)), "secure.bytes"), ("an ordinary mail", "dump", first(lambda m: m.update({"class": "IPM.Note"})), "secure.class")]),
        ("an encrypted mail", case("secure", [mail("m1x", {"k": "cms", "seed": 5, "size": 300})]), [("one byte in it", "dump", first(lambda m: m["attachments"][0].update(sha256="0" * 64)), "mail.file.bytes")]),
        ("a PGP mail", case("secure", [mail("m1x", {"k": "pgp", "seed": 5, "size": 300})], options={"keepOriginals": False}), []),
        ("many mails", case("large", [mail("m1x")], many={"mails": 700}, oneWay=True), [("one of them gone", "dump", lambda d: d["messages"].pop(350), "mail.present")]),
        ("changed values", case("outlook", [mail("m1x"), mail("m2x"), mail("m3x"), mail("m4x", file), mail("m5x"), mail("m6x")], edits=edits("read", "subject", "text", "file", "sent", "importance"), oneWay=True),
         [("the PST as it was before", "export-edited", unedited, check) for check in ("export.state", "rebuilt.subject", "edited.text", "rebuilt.files", "rebuilt.date", "edited.importance")]),
        ("other damage", case("harm", [mail("m1x"), mail("m2x"), mail("m3x")], harm=[{"file": "Inbox", "op": "append", "at": 0, "size": 16, "seed": 1}]), [("a whole mail gone", "dump", lambda d: d["messages"].pop(0), "mail.present")]),
        ("options", case("options", [mail("m1x")], books=card, flags=["--no-contacts"], template=True), []),
        ("the same again", case("repeat", [mail("m1x")], oneWay=True), [("another date", "dump-again", value("m1x", "0x0039", "1"), "again.values")]),
    ]
    failed = 0
    for name, one, touches in faults:
        result = Case(one, work / "clean", tools).run()
        bad = [f["key"] for f in result["findings"]]
        failed += bool(bad)
        print(f"{'ok  ' if not bad else 'FAIL'} {name}, without a fault: {sum(result['passed'].values())} checks {bad or ''}", flush=True)
        for what, step, touch, wanted in touches:
            keys = [f["check"] for f in Case(one, work / "fault", Meddler(tools, step, touch)).run()["findings"]]
            failed += wanted not in keys
            print(f"{'ok  ' if wanted in keys else 'FAIL'} {name}, {what}: {wanted}{'' if wanted in keys else ' was not found, only ' + str(keys)}", flush=True)
    # The programs themselves with an option too few
    def report(good, text):
        nonlocal failed
        failed += not good
        print(f"{'ok  ' if good else 'FAIL'} {text}", flush=True)
    for state in untouched.STATES:              # the file alone, as a program sees it that does not look beside it
        one = case("live", [mail("m1x")], books=card, live={"abook.sqlite": state}, oneWay=True)
        good = Case(one, work / "fault", tools).run()["findings"]
        whole = tbprofile.damage

        def alone(case, root):
            done = whole(case, root)
            for name in ("-wal", "-shm", "-journal"):
                (root / ("abook.sqlite" + name)).unlink(missing_ok=True)
            return done
        tbprofile.damage = alone
        try:
            keys = [f["check"] for f in Case(one, work / "fault", tools).run()["findings"]]
        finally:
            tbprofile.damage = whole
        matters = state in ("wal-rows", "wal-shm", "journal")       # the others have all rows in the file
        report(not good and bool(keys) == matters, f"an address book in the state {state}: {[f['key'] for f in good]} and without the files beside it {keys}")
    class Silent(Meddler):
        def convert(self, folder, *rest, **more):
            run, text, psts = self.tools.convert(folder, *rest, **more)
            if folder.name == "held":
                run.events[-1]["issues"] = []
            return run, text, psts
    calendars = [{"id": "cal1", "name": "Home", "tasks": [], "events": [{"id": "e1x", "title": "e1x talk", "created": 1767604500, "modified": 1767604600, "start": "20260110T100000", "end": "20260110T110000", "tz": "UTC"}]}]
    for file, more in (("local.sqlite", {"calendars": calendars}), ("abook.sqlite", {"books": card})):
        one = case("live", [mail("m1x")], held=file, oneWay=True, **more)
        keys = [f["key"] for f in Case(one, work / "fault", tools).run()["findings"]]
        report(not keys, f"{file} that is held costs only itself: {keys}")
        keys = [f["check"] for f in Case(one, work / "fault", Silent(tools, "", None)).run()["findings"]]
        report("held.named" in keys, f"{file} that is held and not in the report: held.named in {keys}")
    keys = [f["check"] for f in Case(one, work / "fault", Meddler(tools, "held-dump", lambda d: d["messages"].clear())).run()["findings"]]
    report("held.mail" in keys, f"no mail when an address book is held: held.mail in {keys}")
    search = [{"name": "s1x unread", "account": "account1", "terms": "AND (status,isn't,read)", "scope": [["account1", ["Inbox"]]]}]
    for flag, wanted in (("--no-contacts", "contact.number"), ("--no-saved-searches", "options.searches")):
        broken = Case(case("options", [mail("m1x")], books=card, searches=search, flags=[flag], template=True), work / "fault", tools)
        broken.tools = tools
        keys = [f["check"] for f in broken.run()["findings"]]
        report(wanted in keys, f"{flag} that does nothing: {wanted} in {keys}")
    for what, body, old, new, wanted in (("one letter of a signed text", signed, b"two", b"twO", "rebuilt.protected"), ("the place of a meeting", invite(), b"LOCATION:Room", b"LOCATION:Roof", "rebuilt.calendar")):
        whole = Case(case("secure", [mail("m1x", body)], options={"keepOriginals": False}), work / "fault", tools)
        whole.run()
        raw = next(mails[0] for mails in pipeline.read_export(whole.work / "export" / "out").values() if mails)
        keys = []
        for text_of in (raw, raw.replace(old, new)):
            check = Judge()
            check.codes = Counter()
            check.rebuilt(whole.written.mails[0]["facts"], text_of, b"")
            keys.append([f.check for f in check.findings])
        report(old in raw and not keys[0] and wanted in keys[1], f"{what} in the export: {wanted} in {keys}")

    class Over(Case):
        def into(self, profile, pst):
            pst.write_bytes(b"new")

    keys = [f["check"] for f in Over(case("repeat", [mail("m1x")], oneWay=True), work / "fault", tools).run()["findings"]]
    report("again.not-overwritten" in keys, f"a result that is written over: again.not-overwritten in {keys}")

    def star(pst):
        other = pstedit.Pst(pst)
        for message in other.messages():
            message.number(0x0E07, message.record(0x0E07)[2] ^ 1)
        other.save(pst.parent.parent / "other.pst")
        return pst.parent.parent / "other.pst"
    keys = [f["check"] for f in Case(case("repeat", [mail("m1x")], oneWay=True), work / "fault", Meddler(tools, "export-two", star)).run()["findings"]]
    report("again.export" in keys, f"a second export with another mark: again.export in {keys}")
    print(f"\n{failed} checks failed." if failed else "\nEvery fault was found.")
    shutil.rmtree(work, ignore_errors=True)
    return 1 if failed else 0


# fuzz.py does the rest: the batch, the smallest case, the bundle and the summary.
mailgen.Writer.part, mailgen.body_facts, mailgen.facts, mailgen.features = new_part, new_facts, new_mail_facts, new_features
tbprofile.damage, pipeline.reasons, pipeline.options_of, pipeline.Judge = damage, reasons, options_of, Judge
fuzz.KNOWN += json.loads((fuzz.HERE / "known_more.json").read_text("utf-8"))
gen.FAMILIES, gen.make, fuzz.Case = FAMILIES, make, Case
fuzz.MUST_RUN = ["mail.present", "meeting.class", "meeting.start", "meeting.id", "meeting.stays-mail", "secure.bytes", "secure.class", "rebuilt.protected", "rebuilt.calendar", "edit.read", "edit.subject", "edit.text", "edit.sent",
                 "edit.file", "edit.no-original", "edited.bytes", "edited.text", "again.values", "again.export", "again.not-overwritten", "damage.mail.present", "meeting.dates", "meeting.replaces", "contact.present", "event.present", "held.mail"]


class _Selftest:
    main = staticmethod(selftest)


sys.modules["selftest"] = _Selftest           # fuzz.py imports it by this name

if __name__ == "__main__":
    sys.exit(fuzz.main())
