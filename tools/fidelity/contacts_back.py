# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Compares address books that were made from a PST with that PST and, for contacts that came from Thunderbird, with the first book.

The PST is read by pst-validate, and the address book, its vCards and the lists of members by the code here. What must be in a
card comes from MS-OXOCNTC, MS-OXCDATA, RFC 6350 and the sources of Thunderbird, never from what the export writes.

    python tools/fidelity/contacts_back.py --cli <Mail2Pst.Cli> --validator <pst-validate> --tests <Mail2Pst.Core.Tests.dll> [--seeds 20]
    python tools/fidelity/contacts_back.py [--cli <Mail2Pst.Cli>] --validator <pst-validate> --check <x.pst> <book of a folder> <name of the folder>
"""

import argparse
import base64
import collections
import datetime
import hashlib
import json
import os
import random
import re
import shutil
import sqlite3
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent / "fuzz")]

import pim
import tools
from pim import COMMON, CONTACT, PUBLIC

NOTED = PUBLIC + "Thunderbird: "
OWN_UID = PUBLIC + "ContinuMailUid"
SCHEMA = {
    "CREATE TABLE properties (card TEXT, name TEXT, value TEXT)", "CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT)",
    "CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card))", "CREATE INDEX properties_card ON properties(card)", "CREATE INDEX properties_name ON properties(name)"}
# Made by the program that writes the item. A contact loses nothing without them.
MADE = {f"0x{n:04X}" for n in (0x001A, 0x0071, 0x300B, 0x0E07, 0x0E08, 0x0E17, 0x0E20, 0x3008, 0x6604, 0x67F2, 0x67F3)}
PHONES = {"0x3A08": "work", "0x3A1B": "work", "0x3A09": "home", "0x3A2F": "home", "0x3A1C": "cell", "0x3A1F": "", "0x3A21": "pager", "0x3A24": "fax,work", "0x3A25": "fax,home", "0x3A23": "fax", "0x3A1A": "x-primary",
          "0x3A57": "main-number,work", "0x3A1E": "car", "0x3A2D": "isdn", "0x3A4B": "textphone", "0x3A2E": "x-assistant", "0x3A02": "x-callback", "0x3A1D": "x-radio", "0x3A2C": "x-telex"}
# type, whole text, and street, city, state, zip, country, box
ADDRESSES = [("work", CONTACT(0x801B), [CONTACT(n) for n in range(0x8045, 0x804B)]), ("home", CONTACT(0x801A), ["0x3A5D", "0x3A59", "0x3A5C", "0x3A5B", "0x3A5A", "0x3A5E"]),
             ("", CONTACT(0x801C), ["0x3A63", "0x3A5F", "0x3A62", "0x3A61", "0x3A60", "0x3A64"])]
SINGLE = {"0x3001": ("FN", ""), "0x3A17": ("TITLE", ""), "0x3A46": ("ROLE", ""), "0x1000": ("NOTE", ""), "0x3A0C": ("LANG", ""), CONTACT(0x8062): ("IMPP", ""), CONTACT(0x802B): ("URL", "work"), "0x3A50": ("URL", "home"),
          CONTACT(0x804F): ("X-CUSTOM1", ""), CONTACT(0x8050): ("X-CUSTOM2", ""), CONTACT(0x8051): ("X-CUSTOM3", ""), CONTACT(0x8052): ("X-CUSTOM4", ""), "0x3A48": ("RELATED", "spouse"), "0x3A4E": ("RELATED", "manager"),
          "0x3A30": ("RELATED", "assistant"), CONTACT(0x802C): ("X-PHONETIC-FIRST-NAME", ""), CONTACT(0x802D): ("X-PHONETIC-LAST-NAME", ""), CONTACT(0x80D8): ("FBURL", ""), "0x3A43": ("HOBBY", "")}
# The words of the report for values that no line of a card can say.
WORDS = {"0x3A19": "office", "0x3A47": "referred by", "0x3A4A": "customer ID", "0x3A4C": "FTP site", "0x3A07": "government ID", "0x3A10": "employee number", "0x3A0A": "initials",
         "0x0037": "title of the window", "0x0070": "title of the window", **{f"0x{n:04X}": "sender" for n in (0x0041, 0x0042, 0x0064, 0x0065, 0x003B, 0x0C19, 0x0C1A, 0x0C1D, 0x0C1E, 0x0C1F)},
         **{CONTACT(n): "country code" for n in range(0x80DA, 0x80DE)}, **{CONTACT(b + k): "name or number for faxes" for b in (0x80B0, 0x80C0, 0x80D0) for k in (0, 2, 3, 4, 5)}}
# Lines at the end of a note, with the names of Outlook. The values that are a text, one of a few numbers, or a list.
LINES = {"File As": CONTACT(0x8005), "Office Location": "0x3A19", "Spouse/Partner": "0x3A48", "Manager's Name": "0x3A4E", "Assistant's Name": "0x3A30", "Hobbies": "0x3A43", "Phonetic first name": CONTACT(0x802C), "Phonetic last name": CONTACT(0x802D),
         "Phonetic company name": CONTACT(0x802E), "Initials": "0x3A0A", "Customer ID": "0x3A4A", "Account": "0x3A00", "Government ID Number": "0x3A07", "Organizational ID Number": "0x3A10", "Referred By": "0x3A47", "Location": "0x3A0D",
         "Computer Network Name": "0x3A49", "FTP Site": "0x3A4C", "Mileage": COMMON(0x8534), "Billing Information": COMMON(0x8535), "Web Page": CONTACT(0x802B), "Personal Web Page": "0x3A50", "Internet Free-Busy Address": CONTACT(0x80D8), "Language": "0x3A0C",
         "E-mail Display As": CONTACT(0x8080), "E-mail 2 Display As": CONTACT(0x8090), "E-mail 3 Display As": CONTACT(0x80A0), "Home Address": CONTACT(0x801A), "Business Address": CONTACT(0x801B), "Other Address": CONTACT(0x801C),
         "Categories": PUBLIC + "Keywords", "Children": "0x3A58", "Companies": COMMON(0x8539)}
CHOICES = {"Gender": ("0x3A4D", {1: "Female", 2: "Male"}), "Mailing Address": (CONTACT(0x8022), {1: "Home", 2: "Business", 3: "Other"}), "Private": ("0x0036", {1: "Personal", 2: "Yes", 3: "Confidential"}), "Importance": ("0x0017", {0: "Low", 2: "High"})}
# Outlook shows them nowhere, so the report has one line for all of them.
INTERNAL = {"title of the window", "sender", "country code", "other values of Outlook"}
# 0 or No is the same as nothing there, by the documents of Microsoft. Any other 0 must come back.
NOTHING = {"0x0023", "0x0026", "0x0029", "0x0036", "0x0E01", "0x0E2B", "0x1080", "0x1090", "0x1095", "0x3A4D", *(CONTACT(n) for n in (0x8015, 0x8022, 0x8025, 0x8029, 0x8063)), *(COMMON(n) for n in (0x8501, 0x8503, 0x8506, 0x850E, 0x8510, 0x8514, 0x8518))}
REST, MAYBE = "other values of Outlook", "perhaps other values of Outlook"
RANDOM = COMMON(0x8552).split(":")[0] + ":InTransitMessageCorrelator"
JUDGED = {*WORDS, "0x3AFD", "0x3A71", "0x3A72", "0x3A73", "0x3AFE", "0x3FD9", "0x6619", "0x0002", "0x002B", "0x0063", "0x0C17", COMMON(0x85BF), RANDOM, *(CONTACT(n) for n in (0x8023, 0x8026, 0x8027, 0x804D, 0x804E))}
# ISO 3166: the codes, and the names in English and in the language of the country
COUNTRIES = {"DK": ("Denmark", "Danmark"), "SE": ("Sweden", "Sverige")}
MAPI = datetime.datetime(1601, 1, 1)


# ---- Reading an address book ----

def split(text, sign):
    """Where the sign has no backslash before it."""
    return re.findall(r"(?:^|" + re.escape(sign) + r")((?:[^\\" + re.escape(sign) + r"]|\\.)*)", text, re.S)


def plain(text):
    return re.sub(r"\\(.)", lambda m: "\n" if m[1] in "nN" else m[1] if m[1] in "\\,;:" else m[0], text, flags=re.S)


class Line:
    def __init__(self, whole):
        self.whole = whole
        m = re.fullmatch(r"(?:([A-Za-z0-9-]+)\.)?([A-Za-z0-9-]+)((?:;[A-Za-z0-9-]+=(?:\"[^\"]*\"|[^\";:,]*)(?:,(?:\"[^\"]*\"|[^\";:,]*))*)*):(.*)", whole, re.S)
        if not m:
            raise ValueError(f"not a line of a vCard: {whole[:60]!r}")
        self.group, self.name, self.value = m[1], m[2].upper(), m[4]
        self.params = []
        for key, said in re.findall(r";([A-Za-z0-9-]+)=((?:\"[^\"]*\"|[^\";:,]*)(?:,(?:\"[^\"]*\"|[^\";:,]*))*)", m[3]):
            for one in re.findall(r"\"[^\"]*\"|[^\",]+", said):
                self.params.append((key.upper(), re.sub(r"\^(.)", lambda c: {"n": "\n", "^": "^", "'": '"'}.get(c[1], c[0]), one.strip('"'))))

    @property
    def types(self):
        return ",".join(sorted(v.lower() for k, v in self.params if k == "TYPE"))

    @property
    def text(self):
        return plain(self.value)


def kept_of(lines):
    """The values of Outlook in lines of the export."""
    kept = {}
    for l in lines:
        if l.name == "X-CONTINUMAIL-VALUE":
            guid, which, kind, data = l.value.split("/", 3)
            key = f"0x{which}" if set(guid) == {"0"} else f"{{{guid[:8]}-{guid[8:12]}-{guid[12:16]}-{guid[16:20]}-{guid[20:]}}}:" + (re.sub("%(..)", lambda m: chr(int(m[1], 16)), which[1:]).encode("latin-1").decode("utf-8") if which[0] == "=" else f"0x{which}")
            kept[key] = (int(kind, 16), base64.b64decode(data, validate=True))
    return kept


class Card:
    def __init__(self, uid, rows):
        self.uid, self.rows, self.wrong = uid, dict(rows), []
        if len(self.rows) != len(rows):
            self.wrong.append("a row is there twice")
        text = self.rows.pop("_vCard", "")
        if any(len(l.encode("utf-8")) > 75 for l in text.split("\r\n")):
            self.wrong.append("a line is too long")
        if "\n" in text.replace("\r\n", "") or "\r" in text.replace("\r\n", ""):
            self.wrong.append("a line end is not CRLF")
        lines = re.sub(r"\r\n[ \t]", "", text).split("\r\n")
        if lines[:2] != ["BEGIN:VCARD", "VERSION:4.0"] or lines[-3:] != ["UID:" + uid, "END:VCARD", ""]:
            self.wrong.append("the frame of the card")
        self.lines = [Line(l) for l in lines[2:-3]]
        self.kept = kept_of(self.lines)
        self.shown = [l for l in self.lines if not l.name.startswith("X-CONTINUMAIL-")]
        self.added = []
        for mark in [l for l in self.lines if l.name == "X-CONTINUMAIL-NOTE"]:
            self.added = [one[0] for one in json.loads(base64.b64decode(mark.value))[1:]]
            note, block = next((l for l in self.shown if l.name == "NOTE"), None), "\n".join(self.added)
            if note is None or not (note.text == block or note.text.endswith("\n\n" + block)):
                self.wrong.append("the lines of the note are not at its end")
            elif note.text == block:
                self.shown.remove(note)
            else:
                own = Line(note.whole)
                own.value = note.value[:next(i for i in range(len(note.value), -1, -1) if plain(note.value[i:]) == "\n\n" + block)]
                self.shown[self.shown.index(note)] = own
        # What Thunderbird copies out of the card
        def first(name):
            return next((l.text for l in self.shown if l.name == name), None)
        names = [" ".join(plain(p) for p in split(part, ",")) for part in split(next((l.value for l in self.shown if l.name == "N"), ";"), ";")]
        mails = [l.text for l in self.shown if l.name == "EMAIL"]
        for row, value in (("DisplayName", first("FN")), ("FirstName", names[1]), ("LastName", names[0]), ("PrimaryEmail", (mails or [None])[0]), ("SecondEmail", (mails + [None, None])[1]),
                           ("NickName", " ".join(plain(p) for p in split(next((l.value for l in self.shown if l.name == "NICKNAME"), ""), ",")))):
            if (value or "") != self.rows.pop(row, ""):
                self.wrong.append(f"the row {row} differs from the card")
        self.changed = self.rows.pop("LastModifiedDate", None)
        if len(mails) > 0 and [("PREF", "1") in l.params for l in self.shown if l.name == "EMAIL"] != [True] + [False] * (len(mails) - 1):
            self.wrong.append("the first e-mail address is not the preferred one")


class Book:
    def __init__(self, path):
        db = sqlite3.connect(f"file:{Path(path).as_posix()}?mode=ro", uri=True)
        self.wrong = []
        if db.execute("PRAGMA user_version").fetchone()[0] != 4 or db.execute("PRAGMA integrity_check").fetchone()[0] != "ok" or db.execute("PRAGMA journal_mode").fetchone()[0] != "delete":
            self.wrong.append("the version or the state of the database")
        found = {s for (s,) in db.execute("SELECT sql FROM sqlite_master WHERE sql IS NOT NULL")}
        if not SCHEMA <= found or any("continumail_group_values" not in s and "continumail_book" not in s for s in found - SCHEMA):
            self.wrong.append(f"the tables are {found}")
        rows = collections.OrderedDict()
        for card, name, value in db.execute("SELECT card, name, value FROM properties ORDER BY rowid"):
            rows.setdefault(card, []).append((name, value))
        self.cards = [Card(uid, r) for uid, r in rows.items()]
        self.by_uid = {c.uid: c for c in self.cards}
        self.lists = [dict(zip(("uid", "name", "nick", "desc"), r)) for r in db.execute("SELECT uid, name, nickName, description FROM lists ORDER BY rowid")]
        for one in self.lists:
            one["members"] = [c for (c,) in db.execute("SELECT card FROM list_cards WHERE list=? ORDER BY rowid", (one["uid"],))]
            one["kept"] = kept_of([Line(v) for (v,) in db.execute("SELECT value FROM continumail_group_values WHERE list=?", (one["uid"],)) if v.startswith("X-CONTINUMAIL-")]) if any("continumail_group_values" in s for s in found) else {}
            noted = [v.split(":", 1)[1] for (v,) in db.execute("SELECT value FROM continumail_group_values WHERE list=? ORDER BY rowid", (one["uid"],)) if v.startswith("X-CONTINUMAIL-GROUP:")] if any("continumail_group_values" in s for s in found) else []
            if noted != [m for m in one["members"] if m in self.by_uid and any(l.name == "X-CONTINUMAIL-GROUP" for l in self.by_uid[m].lines)]:
                self.wrong.append("the links that are noted for a list are not those in it")
            self.wrong += ["a member of a list has no card" for m in one["members"] if m not in self.by_uid]
        db.close()


# ---- The book against the PST ----

def lines_of(text):
    return text.replace("\r\n", "\n").replace("\r", "\n")


def when(value):
    return MAPI + datetime.timedelta(microseconds=int(value) // 10)


def day_fits(found, instant, exact):
    """The day in the card can be the one that was typed: the plain day says it, and midnight of it is somewhere on Earth at that moment."""
    day = datetime.datetime.strptime(("1604" + found[2:]) if found.startswith("--") else found, "%Y%m%d")
    if exact is not None and (instant is None or abs(instant - exact) <= datetime.timedelta(hours=14)):
        return day == exact
    return abs(instant - day) <= datetime.timedelta(hours=14)


def check_contact(card, item, dump):
    """What is wrong with a card, compared with every value of the contact."""
    p, wrong = item["props"], list(card.wrong)
    free = list(card.shown)
    def usable(key):
        """The text without the characters that no text can have, or None for a blank one. The reader refuses NUL and half a character, so then it is the kept one."""
        v = p.get(key)
        if isinstance(v, dict) and "error" in v and key in card.kept:
            v = card.kept[key][1].decode("utf-16-le", "surrogatepass")
        if not isinstance(v, str):
            return None
        v = re.sub("[\ud800-\udfff]", "\ufffd", re.sub(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]", "", v))
        return lines_of(v) if v.strip() else None

    def odd(key):
        v = p.get(key)
        return isinstance(v, dict) and "error" in v or isinstance(v, str) and bool(re.search(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]", v))

    noted = {k[len(NOTED):]: usable(k) for k in p if k.startswith(NOTED) and usable(k)}

    def take(name, types, value, what):
        for l in free:
            if l.name == name and l.types == types and l.text == value:
                free.remove(l)
                return True
        wrong.append(f"{what}: no line {name} {types} {value!r}")

    for key, (name, types) in SINGLE.items():
        if name == "IMPP" and usable(key) and usable(key) == noted.get("Skype"):
            continue                    # Thunderbird has that name beside the card
        if usable(key):
            take(name, types, usable(key), key)
    if usable("0x3A51") and not usable(CONTACT(0x802B)):
        take("URL", "work", usable("0x3A51"), "0x3A51")
    for key, types in PHONES.items():
        if usable(key):
            if not any(l.name == "TEL" and l.text == usable(key) and l.types == types for l in free) and key == "0x3A1F" and usable(key) in map(lines_of, noted.values()):
                continue            # the import had put it there as well
            take("TEL", types, usable(key), key)

    def parts(name, keys, types=""):
        """A line with parts between semicolons."""
        wanted = [usable(k) if k else None for k in keys]
        found = [l for l in free if l.name == name and l.types == types]
        if not any(wanted):
            return bool(wrong.append(f"{name} {types} should not be there")) if found and name != "ADR" else None
        if not found:
            wrong.append(f"no line {name} {types}")
            return None
        free.remove(found[0])
        seen = [split(part, ",") for part in split(found[0].value, ";")]
        for i, key in enumerate(keys):
            text = "\n".join(plain(x) for x in seen[i]) if i < len(seen) else ""
            if key and text != (wanted[i] or ""):
                wrong.append(f"{key}: {text!r} in {name}, expected {wanted[i]!r}")
            if not key and text:
                wrong.append(f"{name} has a part that nothing says: {text!r}")
        return True
    parts("N", ["0x3A11", "0x3A06", "0x3A44", "0x3A45", "0x3A05"])
    # The office is the second part of the work address, unless a card of Thunderbird had something there
    office = "0x3A19" if usable("0x3A19") and "Business address extension" not in noted else None
    site = usable("0x3A4C") if re.match(r"(https?|s?ftp|ftps)://[^/?#\s]", usable("0x3A4C") or "", re.I) else None
    if site and site not in (usable(CONTACT(0x802B)) or usable("0x3A51"), usable("0x3A50")):
        take("URL", "", site, "0x3A4C")
    for types, whole, keys in ADDRESSES:
        if not types and any(re.fullmatch(r"(Home|Business) address \d+", n) and re.findall(r"\S+", v) == [w for k in keys if usable(k) for w in usable(k).split()] for n, v in noted.items()):
            free = [l for l in free if l.name != "ADR" or l.types]      # the import had put this one there as well
        elif any(usable(k) for k in keys) or types == "work" and office and not usable(whole):
            street, city, state, code, country, box = keys
            parts("ADR", [box, office if types == "work" else None, street, city, state, code, country], types)
        elif usable(whole):
            hit = [l for l in free if l.name == "ADR" and l.types == types]
            if not hit or "\n".join(plain(x) for x in split(split(hit[0].value, ";")[2], ",")) != usable(whole):
                wrong.append(f"{whole}: the address is only a text, and it is not in the card")
            else:
                free.remove(hit[0])
    org = next((l for l in free if l.name == "ORG"), None)
    if usable("0x3A16") or usable("0x3A18"):
        found = [plain(x) for x in split(org.value, ";")] if org else [""]
        for key, text in (("0x3A16", found[0]), ("0x3A18", "; ".join(found[1:]))):
            if text != (usable(key) or ""):
                wrong.append(f"{key}: {text!r} in ORG, expected {usable(key)!r}")
    if org:
        free.remove(org)
    nick = next((l for l in free if l.name == "NICKNAME"), None)
    if usable("0x3A4F") and (not nick or ", ".join(plain(x) for x in split(nick.value, ",")) != usable("0x3A4F")):
        wrong.append("0x3A4F: the nickname")
    if nick:
        free.remove(nick)

    # Addresses: SMTP, or one of Exchange whose SMTP address stands beside it
    wanted = []
    for block in (0x8080, 0x8090, 0x80A0):
        kind, address, smtp = (p.get(CONTACT(block + k)) for k in (2, 3, 4))
        if kind in (None, "SMTP") and address:
            wanted.append(address)
        elif kind == "EX" and smtp:
            wanted.append(smtp)
    mails = [l for l in free if l.name == "EMAIL"]
    if [l.text for l in mails][:len(wanted)] != wanted or any(l.text not in map(lines_of, noted.values()) for l in mails[len(wanted):]):
        wrong.append(f"the e-mail addresses are {[l.text for l in mails]}, expected {wanted}")
    free = [l for l in free if l.name != "EMAIL"]

    for tag, exact, name in (("0x3A42", CONTACT(0x80DE), "BDAY"), ("0x3A41", CONTACT(0x80DF), "ANNIVERSARY")):
        found = next((l for l in free if l.name == name), None)
        if tag in p or exact in p:
            if not found or not day_fits(found.value, when(p[tag]) if tag in p else None, when(p[exact]) if exact in p else None):
                wrong.append(f"{name}: {found and found.value}, stored {p.get(tag) and when(p[tag])} {p.get(exact) and when(p[exact])}")
        if found:
            free.remove(found)
    if p.get("0x3A4D") in (1, 2):
        take("GENDER", "", "FM"[p["0x3A4D"] - 1], "gender")
    for key, name, types in ((PUBLIC + "Keywords", "CATEGORIES", ""), ("0x3A58", "RELATED", "child")):
        if isinstance(p.get(key), list):
            hits = [l for l in free if l.name == name and l.types == types]
            seen = [plain(x) for l in hits for x in split(l.value, ",")] if name == "CATEGORIES" else [l.text for l in hits]
            if name == "CATEGORIES" and seen != p[key]:
                seen = [x.translate(pim.pimgen.mailgen.CATEGORY) for x in seen]          # Outlook has another comma, and the field has the exact name
            if seen != [lines_of(x) for x in p[key] if x.strip()]:
                wrong.append(f"{key}: {seen}, expected {p[key]}")
            free = [l for l in free if l not in hits]

    photos = [a for a in item["attachments"] if a["props"].get("0x7FFF")]
    files = [a for a in item["attachments"] if not a["props"].get("0x7FFF")]
    data = [base64.b64decode(l.text.partition(";base64,")[2]) for l in free if l.name == "PHOTO" and l.text.startswith("data:image/")]
    if [hashlib.sha256(d).hexdigest() for d in data] != [content(a) for a in photos]:
        wrong.append("the photo")
    free = [l for l in free if l.name != "PHOTO"]
    kept = [(dict(l.params)["X-NAME"], hashlib.sha256(base64.b64decode(l.value)).hexdigest()) for l in card.lines if l.name == "X-CONTINUMAIL-FILE"]
    if kept != [(re.sub("[^A-Za-z0-9_.~-]", lambda m: "".join(f"%{b:02X}" for b in m[0].encode()), a["props"].get("0x3707", "")), content(a)) for a in files]:
        wrong.append("the attached files")

    # What the import had noted is a line again, or a row beside the card
    everything = [lines_of(v) for v in noted.values()]
    if "0x1000" not in p and "0x1009" in p and isinstance(p.get("0x3FD9"), str):
        # The note is only formatted text, which nothing here reads. Outlook had made a preview of it.
        free = [l for l in free if l.name != "NOTE" or l.text != lines_of(p["0x3FD9"]) and not (len(p["0x3FD9"]) >= 255 and l.text.startswith(lines_of(p["0x3FD9"])))]
    for l in free:
        parts = "\n".join(plain(x) for part in split(l.value, ";") if part for x in split(part, ","))
        if not any(parts.strip() in v or l.text.strip() in v or v.strip() in l.text or l.name in v for v in everything):
            wrong.append(f"a line that nothing says: {l.whole[:80]}")
    pool = "\n".join([l.text for l in card.shown] + ["\n".join(plain(x) for x in split(l.value, ",")) for l in card.shown if l.name == "ADR"] + ["\n".join(plain(x) for x in split(split(l.value, ";")[2], ",")) for l in card.shown if l.name == "ADR"] + [lines_of(v) for v in card.rows.values()])
    for name, value in noted.items():
        if value.strip() not in pool and NOTED + name not in card.kept:
            wrong.append(f"the field {name!r} is lost")

    note = next((l.text for l in card.shown if l.name == "NOTE"), None)
    # Every other value is in the card as it is
    carried = {*SINGLE, *PHONES, *(k for _, _, ks in ADDRESSES for k in ks), "0x3A11", "0x3A06", "0x3A44", "0x3A45", "0x3A05", "0x3A16", "0x3A18", "0x3A4F", "0x3A42", "0x3A41", CONTACT(0x80DE), CONTACT(0x80DF), PUBLIC + "Keywords", "0x3A58"}
    if wanted:
        carried |= {CONTACT(b + 3) for b in (0x8080, 0x8090, 0x80A0) if p.get(CONTACT(b + 3)) in wanted}
        carried |= {CONTACT(b + 4) for b in (0x8080, 0x8090, 0x80A0) if p.get(CONTACT(b + 2)) == "EX"}
    if p.get("0x3A4D") in (1, 2):
        carried.add("0x3A4D")
    # Two days that no clock can make one of: the card has one of them, so both values must be there.
    apart = {exact for tag, exact in (("0x3A42", CONTACT(0x80DE)), ("0x3A41", CONTACT(0x80DF))) if tag in p and exact in p and abs(when(p[tag]) - when(p[exact])) > datetime.timedelta(hours=14)}
    told = set()
    clean = {k: usable(k) if isinstance(v, str) or isinstance(v, dict) and "error" in v else v for k, v in p.items()}
    for key, value in p.items():
        blank = is_nothing(key, value, p)
        if key in MADE or key == OWN_UID or blank or key == COMMON(0x8540):
            continue
        if key in carried and not odd(key) and key not in apart or key.startswith(NOTED) and not odd(key):
            continue
        if key not in card.kept and follows(key, value, p, wanted, card, clean):
            continue
        if key not in card.kept:
            wrong.append(f"{key} = {str(value)[:60]!r} is nowhere")
        elif why := different(card.kept[key], value):
            wrong.append(f"{key}: {why}")
        told.add(key)
    # Each line of the note says a value of the PST, and what a person can read has one
    flat = lambda text: re.sub(r"[\s,]", "", text)
    kinds_of_own = own_kinds(p)
    lined, own_note = set(), next((l.text for l in card.shown if l.name == "NOTE"), "")
    for line in card.added:
        name, _, says = line.partition(": ")
        if name in LINES:
            v = p.get(LINES[name])
            if flat("".join(usable_of(x) for x in v) if isinstance(v, list) else usable(LINES[name]) or "") != flat(says):
                wrong.append(f"the note says {line[:60]!r}, and the PST {str(v)[:60]!r}")
            lined.add(LINES[name])
        elif name in CHOICES and says in CHOICES[name][1].values():
            key, all_of = CHOICES[name]
            if all_of.get(p.get(key)) != says and not (name == "Private" and p.get(COMMON(0x8506)) and says == "Yes" and key not in p) and not (name == "Importance" and p.get("0x0026") in (1, -1)):
                wrong.append(f"the note says {line!r}, and the PST {p.get(key)!r}")
            lined.add(key)
        elif name in ("E-mail", "E-mail 2", "E-mail 3"):
            block = {"E-mail": 0x8080, "E-mail 2": 0x8090, "E-mail 3": 0x80A0}[name]
            if says != f"{p.get(CONTACT(block + 3))} ({p.get(CONTACT(block + 2))})":
                wrong.append(f"the note says {line!r}")
        elif name == "Reminder":
            at = datetime.datetime.strptime(says.replace("(UTC", "").rstrip(")"), "%Y-%m-%d %H:%M %z").astimezone(datetime.timezone.utc).replace(tzinfo=None)
            if at not in [when(p[k]).replace(second=0, microsecond=0) for k in (COMMON(0x8502), COMMON(0x8560)) if k in p]:
                wrong.append(f"the note says {line!r}")
        elif name == "Flag":
            for word, key in (("start", 0x8104), ("due", 0x8105), ("completed", 0x810F)):
                for day in re.findall(rf", {word} (\d{{4}}-\d\d-\d\d)", says):
                    if not any(k.lower().endswith(f":0x{key:04x}") and str(when(v))[:10] == day for k, v in p.items() if isinstance(v, (int, str)) and str(v).isdigit()):
                        wrong.append(f"the note says {line!r}, and no date in the PST does")
            if p.get(COMMON(0x8530)) and not says.startswith(flat_line(p[COMMON(0x8530)])):
                wrong.append(f"the note says {line!r}")
        elif name in kinds_of_own and own_line(p.get(PUBLIC + name), kinds_of_own[name]) is not None:
            if own_line(p[PUBLIC + name], kinds_of_own[name]) != says:
                wrong.append(f"the note says {line!r}, and the PST {p[PUBLIC + name]!r}")
        elif name != "Mailing Address" and flat(says) not in flat(str(p.get(PUBLIC + name))):
            wrong.append(f"the note says {line!r}, and nothing in the PST does")
        if "/o=" in line.lower():
            wrong.append("an address of Exchange is in the note")
    if card.added or notes_on():
        for name, kind in kinds_of_own.items():
            if (text := own_line(p.get(PUBLIC + name), kind)) is not None and f"{name}: {text}" not in [*card.added, *own_note.split("\n")]:
                wrong.append(f"the field {name!r} of the user has no line in the note")
        for name, key in LINES.items():
            if key in WORDS and key in card.kept and key in told and not odd(key) and usable(key) and not says_nothing(key, p[key], clean, note) and "/o=" not in usable(key).lower() and key not in lined \
                    and not (key == "0x3A19" and office or key == "0x3A4C" and site) and not any(flat(l) == flat(f"{name}:{usable(key)}") for l in own_note.split("\n")):
                wrong.append(f"{name} has no line in the note")
    said = [(WORDS.get(k, REST), odd(k)) for k, v in p.items() if k in JUDGED and k in card.kept and k in told and not says_nothing(k, v, clean, note) and k not in lined]
    # The name of somebody in Exchange, which no line of the card has
    for b in (0x8080, 0x8090, 0x80A0):
        name, address, smtp = (usable(CONTACT(b + n)) for n in (0, 3, 4))
        if "/o=" in (address or "").lower() and CONTACT(b + 3) in told and (smtp is None or smtp not in [l.text for l in card.shown if l.name == "EMAIL"]) or "/o=" in (smtp or "").lower() and CONTACT(b + 4) in told and smtp not in (address, name):
            said.append((REST, False))
    # A text with odd characters can be told as that, when a line has it without them.
    said = [(word, o) for word, o in said if not (word == "office" and office or word == "FTP site" and site)]
    words = {MAYBE if word in INTERNAL and all(o for w, o in said if w in INTERNAL) else REST if word in INTERNAL else word for word, _ in said}
    if card.kept and not any(l.name == "X-CONTINUMAIL-SEAL" for l in card.lines):
        wrong.append("the kept values have no seal")
    if (stamp := card.changed) is not None and int(stamp) != int((when(p["0x3008"]) - datetime.datetime(1970, 1, 1)).total_seconds()):
        wrong.append("the time of the last change")
    return wrong, words


def is_nothing(key, value, p):
    """A missing value says the same."""
    if key.startswith(PUBLIC):
        return value is None or isinstance(value, str) and not value.strip()
    return value is None or isinstance(value, str) and not value.strip() or key == "0x0017" and value == 1 or isinstance(value, (bool, int, float)) and value == 0 and key in NOTHING and not (key == COMMON(0x8501) and p.get(COMMON(0x8503)))


def own_kinds(p):
    """The kinds of the fields in the list of the item (MS-OXOCFG 2.2.7.1.3)."""
    data, kinds, at = pim.raw(p[COMMON(0x8540)]) if isinstance(p.get(COMMON(0x8540)), dict) else b"", {}, 6
    for _ in range(int.from_bytes(data[2:6], "little")):
        n = int.from_bytes(data[at + 10:at + 12], "little")
        name, at = data[at + 12:at + 12 + 2 * n].decode("utf-16-le"), at + 12 + 2 * n
        for _ in range(5):
            at += 1 + data[at]
        kinds[name], at = int.from_bytes(data[at:at + 4], "little"), at + 4
        while size := int.from_bytes(data[at:at + 4], "little"):
            at += 4 + size
        at += 4
    return kinds


def own_line(value, kind):
    """A number or an answer as Outlook shows it. None for anything else."""
    if isinstance(value, bool):
        return "Yes" if value else "No"
    if kind == 6 and isinstance(value, int):
        return f"{value} minute{'s' * (value != 1)}"
    if isinstance(value, (int, float)):
        return f"{value * 100 if kind == 2 else value:g}" + "%" * (kind == 2)
    return None


def notes_on():
    return os.environ.get("M2P_CONTACT_NOTES") != "0"


def flat_line(text):
    return ", ".join(l.strip() for l in usable_of(text).splitlines() if l.strip())


def usable_of(text):
    return re.sub("[\ud800-\udfff]", "\ufffd", re.sub(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]", "", text))


def says_nothing(key, value, p, note):
    """A value that Outlook writes by itself, and that tells a person nothing which the card does not say. Each with where that is written."""
    text = value.strip() if isinstance(value, str) else None
    data = pim.raw(value) if isinstance(value, dict) and "base64" in value else None
    if isinstance(value, dict) and data is None:
        return False
    if isinstance(value, (bool, int)) and value == 0 and key not in ("0x0017", COMMON(0x8501)) and not key.startswith(PUBLIC):
        return True                     # it is kept, and nobody sees it
    names = [p[k].strip() for k in ("0x3A06", "0x3A44", "0x3A11", "0x3A05") if isinstance(p.get(k), str) and p[k].strip()]
    window = " ".join(names) or str(p.get("0x3A16") or "").strip()        # MS-OXOCNTC 2.2.1.11.1
    shown = p.get("0x3001") if isinstance(p.get("0x3001"), str) else ""
    if WORDS.get(key) == "sender":      # MS-OXOMSG 2.2.1.48 to 58: an item that nobody sent has no sender
        said = [text] if text is not None else [t.decode("latin-1") for t in re.split(rb"[\0:]", data[24:] if len(data) > 24 else data) if t]
        return all(t.upper() == "UNKNOWN" for t in said)
    if key in ("0x3FD9", "0x6619"):     # what the list of Outlook shows under a name
        return text is not None and note is not None and note.startswith(lines_of(value).rstrip("\n"))
    if key == COMMON(0x85BF):           # MS-OXOFLAG 2.2.1.11
        return value == p.get("0x0E06")
    if key == "0x002B":                 # MS-OXOMSG 2.2.1.42: true for 1 and 2
        return value == (p.get("0x0036") in (1, 2))
    if key == "0x0002":                 # a mail can be sent on, unless it is private
        return bool(value) or p.get("0x0036") == 2
    if key in ("0x0063", "0x0C17"):     # MS-OXOFLAG 2.2.1.4: with a flag it is true
        return bool(p.get("0x1090"))
    if key == RANDOM:                   # RFC 9562 4.1 and 4.2: the version and the variant of a random UUID
        import uuid
        one = uuid.UUID(bytes_le=data) if data and len(data) == 16 else None
        return one is not None and one.variant == uuid.RFC_4122 and one.version == 4
    if key == CONTACT(0x8026) or key == CONTACT(0x8023):        # MS-OXOCNTC 2.2.1.1.13 and 2.2.1.10.18
        return True
    if key == CONTACT(0x8027):          # numbers of the three e-mail addresses, MS-OXOCNTC 2.2.1.2
        return isinstance(value, list) and set(value) <= {0x8080, 0x8090, 0x80A0}
    if key in (CONTACT(0x804D), CONTACT(0x804E)):       # MS-OXOCNTC 2.2.1.5.3: the entry ID of an appointment on that day
        return data is not None and len(data) == 24 and data[:4] == b"\0\0\0\0" and any(k in p for k in (("0x3A42", CONTACT(0x80DE)) if key == CONTACT(0x804D) else ("0x3A41", CONTACT(0x80DF))))
    if key == "0x0037":
        return re.sub("^\x01.", "", value, flags=re.S).strip() in (window, shown.strip(), str(p.get(CONTACT(0x8005))).strip())
    if key == "0x0070":
        return set(re.split(r"[\s,]+", text)) <= set(re.split(r"[\s,]+", f"{shown} {window} " + re.sub("^\x01.", "", str(p.get("0x0037") or ""), flags=re.S)))
    if key == "0x3A0A":
        three = [p[k].strip() for k in ("0x3A06", "0x3A44", "0x3A11") if isinstance(p.get(k), str) and p[k].strip()]
        letters = "".join(c for c in text if c.isalnum()).lower()
        return letters in ("".join(n[0] for n in three).lower(), "".join(w[0] for n in three for w in re.split(r"[\s,]+", n) if w).lower())
    if WORDS.get(key) == "country code":        # MS-OXOCNTC 2.2.1.3.6
        letters = {1: "0x3A5A", 2: CONTACT(0x8049), 3: "0x3A60"}.get(p.get(CONTACT(0x8022)))
        country = p.get({CONTACT(0x80DA): "0x3A5A", CONTACT(0x80DB): CONTACT(0x8049), CONTACT(0x80DC): "0x3A60"}.get(key, letters))
        return isinstance(country, str) and country.strip() in COUNTRIES.get(text, ())
    if WORDS.get(key) == "name or number for faxes":      # MS-OXOCNTC 2.2.1.2: name@number for each number of a fax
        block, part = int(key[-4:], 16) & 0xFFF0, int(key[-1], 16)
        number, name = p.get({0x80B0: "0x3A23", 0x80C0: "0x3A24", 0x80D0: "0x3A25"}[block]), p.get(CONTACT(block + 4))
        if part == 2:
            return text == "FAX"
        if part == 5:
            data = data[24:].decode("utf-16-le").split("\0")
            return data[0] in (window, shown.strip()) and data[1:3] == ["FAX", f"{name}@{number}"]
        return bool(number) and text == f"{name}@{number}" if part == 3 else text in (window, shown.strip())
    return False


def follows(key, value, p, mails, card, clean):
    """The value says nothing that the lines of the card do not say."""
    for at, block in enumerate((0x8080, 0x8090, 0x80A0)):
        address = p.get(CONTACT(block + 3))
        if key == CONTACT(block) and [value] == [l.text for l in card.shown if l.name == "EMAIL"][at:at + 1]:
            return True                 # the import names an address after itself
        if address in mails:
            if key == CONTACT(block + 2):
                return value == "SMTP"
            if key == CONTACT(block + 4):
                return value == address
            if key == CONTACT(block + 5):       # MS-OXCDATA 2.2.5.1, without rich text
                data = pim.raw(value)
                return data[4:20].hex() == "812b1fa4bea310199d6e00dd010f5402" and data[20:24] == b"\0\0\1\x80" and data[24:].decode("utf-16-le").split("\0")[1:] == ["SMTP", address, ""]
    if key == CONTACT(0x8028):          # MS-OXOCNTC 2.2.1.2.11 and 12: which addresses there are. The import counts them from the first
        return value == list(range(min(len(mails), 3)))
    if key == CONTACT(0x8029):
        return value == (1 << min(len(mails), 3)) - 1
    if key == CONTACT(0x8015):          # MS-OXOCNTC 2.2.1.8.1: there is a picture, and the card has it
        return value and any(l.name == "PHOTO" for l in card.shown)
    if key in ("0x1080", "0x3FDE"):     # MS-OXOCNTC 2.2.1.11.3: the icon of every contact; and the code page that the import writes
        return value == {"0x1080": 512, "0x3FDE": 65001}[key]
    if key in ("0x0037", "0x0070", CONTACT(0x8005), CONTACT(0x8006)):       # the import makes them of the name, or of the company when there is no name
        texts = {k: clean.get(k) or "" for k in ("0x3001", "0x3A45", "0x3A06", "0x3A44", "0x3A11", "0x3A05", "0x3A16")}
        name = texts["0x3001"] or " ".join(texts[k] for k in ("0x3A45", "0x3A06", "0x3A44", "0x3A11", "0x3A05") if texts[k])
        if key == CONTACT(0x8006):
            return int(value) == (0x3A16 if not name and texts["0x3A16"] and not clean.get("0x3A4F") else -1)
        name = name or texts["0x3A16"]
        if not name and key == CONTACT(0x8005):         # or the first other value that says who it is
            numbers = [clean.get(k) for k in ("0x3A1C", "0x3A09", "0x3A08", "0x3A1F", "0x3A21", "0x3A24", "0x3A25", "0x3A23", CONTACT(0x8062), CONTACT(0x802B), "0x3A51", "0x3A50", "0x3A1E", "0x3A2D", "0x3A57", "0x3A2E", "0x3A02", "0x3A1D", "0x3A4B")]
            name = next((t for t in (clean.get("0x3A4F"), *mails[:1], *numbers) if t), "")
        return lines_of(re.sub("^\x01.", "", value, flags=re.S)).strip() == lines_of(name).strip()
    if key == "0x3A51":
        return value == p.get(CONTACT(0x802B)) or not str(p.get(CONTACT(0x802B)) or "").strip()
    kinds = [types for types, _, _ in ADDRESSES if any(l.name == "ADR" and l.types == types for l in card.shown)]
    if key == CONTACT(0x8022):
        return kinds and int(value) == {"home": 1, "work": 2, "": 3}[kinds[0]]
    chosen = {1: 1, 2: 0, 3: 2}.get(p.get(CONTACT(0x8022)), next((i for i, a in enumerate(ADDRESSES) if a[0] in kinds), None))
    letters = ["0x3A29", "0x3A27", "0x3A28", "0x3A2A", "0x3A26", "0x3A2B"]
    if chosen is not None and key in letters:
        _, whole, parts = ADDRESSES[chosen]
        if key == "0x3A29" and chosen == 0 and value == p.get("0x3A19") and not clean.get(parts[0]):
            return True                 # the import puts the office and the street together
        return (p.get(whole) if key == "0x3A29" and not any(clean.get(k) for k in parts) else p.get(parts[letters.index(key)])) == value
    for types, whole, parts in [*ADDRESSES, *([("", "0x3A15", ADDRESSES[chosen][2])] if chosen is not None else [])]:
        if key == whole:
            if key == "0x3A15" and chosen == 0 and value == p.get("0x3A19") and not any(clean.get(k) for k in parts):
                return True             # as above
            if key == "0x3A15" and value == p.get(ADDRESSES[chosen][1]) and not any(clean.get(k) for k in parts):
                return True
            said = [p[k] for k in parts if isinstance(p.get(k), str) and p[k].strip()]
            return not said and any(l.name == "ADR" and l.types == types and "\n".join(plain(x) for x in split(split(l.value, ";")[2], ",")) == lines_of(value) for l in card.shown) or sorted(re.findall(r"\w+", value)) == sorted(re.findall(r"\w+", " ".join(said)))
    return False


def content(attachment):
    v = attachment["props"].get("0x3701")
    return v.get("sha256") if isinstance(v, dict) else None


def different(kept, value):
    kind, data = kept
    if isinstance(value, dict) and "error" in value:
        text = data.decode("utf-16-le", "surrogatepass")
        return None if kind == 0x1F and re.search("[\x00\ud800-\udfff]", text) else "the reader refuses it, but the kept one has nothing odd"
    if isinstance(value, dict):
        return None if hashlib.sha256(data).hexdigest() == value.get("sha256") else "other bytes"
    if kind == 0x1F:
        return None if data.decode("utf-16-le", "surrogatepass") == value else "another text"
    if kind in (0x2, 0x3, 0xB):
        return None if int.from_bytes(data[:4 if kind == 3 else 2], "little", signed=kind != 0xB) == int(value) else "another number"
    if kind == 0x40:
        return None if int.from_bytes(data, "little") == int(value) else "another time"
    if kind == 0x5:
        return None if struct.unpack("<d", data)[0] == float(value) else "another number"
    if kind == 0x101F:                  # a count, where each text begins, and the texts
        starts = [*struct.unpack_from(f"<{len(value)}I", data, 4), len(data)]
        return None if int.from_bytes(data[:4], "little") == len(value) and [data[a:b].decode("utf-16-le", "surrogatepass").rstrip("\0") for a, b in zip(starts, starts[1:])] == value else "other texts"
    if kind == 0x1003:
        return None if list(struct.unpack(f"<{len(data) // 4}i", data))[-len(value):] == value else "other numbers"
    return f"a value of the kind {kind:#x}, which nothing compares"


def entries(value):
    """MS-OXOCNTC 2.2.2.2: (kind of member, which address, node or (name, type, address))."""
    for one in value or []:
        b = pim.raw(one)
        kind, which = 0, 0
        if b[4:20].hex() == "c091add3519dcf11a4a900aa0047faa4":
            kind, which, b = b[20] & 15, b[20] >> 4 & 7, b[21:]
        yield kind, which, struct.unpack_from("<I", b, 20)[0] if kind in (3, 4) else tuple(b[24:].decode("utf-16-le").split("\0")[:3])


def crc(values):
    """ISO 8802-3 from 0, and not turned around at the end."""
    c = 0
    for byte in b"".join(values):
        c ^= byte
        for _ in range(8):
            c = c >> 1 ^ (0xEDB88320 if c & 1 else 0)
    return c


def units(text):
    """Characters as Thunderbird counts them."""
    return len(text.encode("utf-16-le", "surrogatepass")) // 2


def is_lost(name, about):
    """What was measured in the write window of 162 and 153 ESR: Thunderbird does not find its own list with these texts."""
    def spaced(t):
        return t != " ".join(re.split(r"[\s\x00-\x1f\x7f-\x9f\u2800]+", t)).strip() or ";" in t or re.search("[\u00ad\u200b\u200c\u200e\u200f\u2028\u2029\u2060\ufeff]", t)
    lonely = r"@(\s|$)|\s@."
    return bool(not name or spaced(name) or "\\" in name or (spaced(about) or re.search("[<>]", about) or re.search(lonely, about) if about else re.search('["<>]', name) or re.search(lonely, name)) or units(name + about) > 890 or not about and units(name) > 445 and re.search(r'[.,:()\[\]"<>@]', name))


def is_plain(text):
    """It has nothing that Thunderbird can read in another way, so it must stay exactly as it is."""
    return text == text.strip() and "  " not in text and not re.search(r'[;<>@"\\\x00-\x1f\x7f-\xa0\u00ad\u200b\u200c\u200e\u200f\u2028\u2029\u2060\u2800\ufeff]|=\?', text)


def near(own, shown):
    """The other text has every letter in its order, or the first of them and a mark that some are missing."""
    word = lambda t: "".join(re.findall(r"\w", t.replace("@", " at ")))
    return word(own) == word(shown) or shown.endswith("\u2026") and word(own).startswith(word(shown))


def texts_wrong(own, notes, one, told):
    """What is wrong with the texts of a list, beside those of its group. Counts what the report must say."""
    name, about = one["name"], one["desc"] or ""
    number = re.search(r" \((\d+)\)$", name) if name != own else None
    base = name[:number.start()] if number else name
    if is_lost(name, about):
        yield f"Thunderbird does not find the list {name!r} with {about!r}"
    nameless = base == "Contact group" and not re.sub("[\\s\u00ad\u200b-\u200f\u2028\u2029\u2060\u2800\ufeff]", "", own)
    if not nameless and not near(own, base) or not near(notes, about):
        yield f"{name!r} and {about!r} are not {own!r} and {notes!r}"
    size = units
    if base != own and not nameless and is_plain(own) and size(own) <= (770 if notes else 390) or about != notes and is_plain(notes) and size(base + notes) <= 780:
        yield f"{own!r} or {notes!r} needed no change"
    if about and size(name + about) > 800:
        yield f"{name!r} and {about!r} are too long together"
    if about and base.endswith("\u2026") and not own.endswith("\u2026") and size(own) <= 760:
        yield f"{own!r} was cut and not its notes"
    told["group-name-numbered"] += bool(number)
    told["contact-group-unnamed"] += nameless
    for kind, was, now in (("name", own, base), ("notes", notes, about)):
        cut = now.endswith("\u2026") and not was.endswith("\u2026")
        told[f"group-{kind}-cut"] += cut
        told[f"group-{kind}-changed"] += was != now and not (kind == "name" and nameless) and not (cut and was.startswith(now[:-1]))


def twins(book):
    keys = [(l["name"].lower(), (l["desc"] or l["name"]).lower()) for l in book.lists]
    return ["Thunderbird cannot tell two lists apart"] if len(set(keys)) != len(keys) else []


TEXTS = ["contact-group-unnamed"] + [f"group-{what}" for what in ("name-numbered", "name-cut", "name-changed", "notes-cut", "notes-changed")]


def check_book(book, dump, folder):
    """(what is wrong, how often each kind was told)"""
    items = [m for m in dump["messages"] if m["folder"][-1] == folder]
    people = [m for m in items if m["class"].startswith("IPM.Contact")]
    groups = [m for m in items if m["class"].startswith("IPM.DistList")]
    own = [c for c in book.cards if any(l.name in ("X-CONTINUMAIL-MEMBER", "X-CONTINUMAIL-GROUP") for l in c.lines)]
    links = [c for c in own if any(l.name == "X-CONTINUMAIL-GROUP" for l in c.lines)]
    cards = [c for c in book.cards if c not in own]
    wrong, counts = [("book", w) for w in book.wrong], collections.Counter()
    if len(cards) != len(people) or len(book.lists) != len(groups):
        return wrong + [("book", f"{len(cards)} cards and {len(book.lists)} lists, expected {len(people)} and {len(groups)}")], counts
    for c, m in zip(cards, people):
        try:
            bad, told = check_contact(c, m, dump)
        except (ValueError, KeyError, IndexError) as error:
            bad, told = [f"{type(error).__name__}: {error}"], set()
        wrong += [(f"contact {m['node']}", w) for w in bad]
        counts.update(told)
        if OWN_UID in m["props"] and c.uid != m["props"][OWN_UID] and [x["props"].get(OWN_UID) for x in people].count(c.uid) == 0 and [x["props"].get(OWN_UID) for x in people].count(m["props"][OWN_UID]) == 1:
            wrong.append((f"contact {m['node']}", "it lost its UID"))
    if len({c.uid for c in book.cards} | {g["uid"] for g in book.lists}) != len(book.cards) + len(book.lists):
        wrong.append(("book", "a UID is there twice"))

    def writes_there(node, single):
        """Outlook writes to the first address of the contact. The card can have only another one, or none, because Thunderbird cannot write to the first."""
        p, mail = everyone[node]["props"], name(card_of[node])[1]
        if not mail:
            return single[1] != "SMTP" or not single[2]
        return mail in (p.get(CONTACT(0x8083)), p.get(CONTACT(0x8084))) or mail not in [p.get(CONTACT(n)) for n in (0x8093, 0x8094, 0x80A3, 0x80A4)]

    card_of = {m["node"]: c for c, m in zip(cards, people)}
    everyone = {m["node"]: m for m in dump["messages"]}

    def name(card):
        return next((l.text for l in card.shown if l.name == "FN"), ""), next((l.text for l in card.shown if l.name == "EMAIL"), "")

    # Thunderbird takes a card for the first list with its name whose description, or else whose name, is the address. Letter case does not count.
    list_of = {m["node"]: g for g, m in zip(book.lists, groups)}

    def link(node):
        """The card that Thunderbird takes for the list of this group. None when a vCard cannot say it."""
        if node not in list_of:
            return None
        title, about = list_of[node]["name"], list_of[node]["desc"] or list_of[node]["name"]
        found = [c for c in links if name(c) == (title, about)]
        if len(found) != 1 and title == lines_of(title).strip() and about == about.strip() and (title + about).isprintable():
            wrong.append((f"group {node}", f"{len(found)} cards link its list"))
        return found[0] if len(found) == 1 else None

    def members(m, above):
        p = m["props"]
        listed, singles = p.get(CONTACT(0x8055)) or [], [e[2] for e in entries(p.get(CONTACT(0x8054)))]
        if listed and crc(map(pim.raw, listed)) != p[CONTACT(0x804C)] & 0xFFFFFFFF:
            yield from (("address", s) for s in singles)
            return
        for (kind, which, what), single in zip(entries(listed), singles):
            if kind == 4 and link(what):
                yield "card", link(what).uid
                continue
            if kind == 4 and what in above:
                continue
            if kind == 4:
                yield from members(everyone[what], above | {what})
            elif kind == 3 and what in card_of and (which == 4 and writes_there(what, single) or single[2] == name(card_of[what])[1]):
                yield "card", card_of[what].uid
            else:
                yield "address", single
    wrong += [("book", w) for w in twins(book)]
    for one, m in zip(book.lists, groups):
        p = m["props"]
        titled = lines_of(p.get(CONTACT(0x8053)) or p.get("0x3001") or "")
        notes = lines_of(p["0x1000"]) if isinstance(p.get("0x1000"), str) and "\x07" not in p["0x1000"] and p["0x1000"].strip() else one["desc"] or ""
        wrong += [(f"group {m['node']}", w) for w in texts_wrong(titled, notes, one, counts)]
        # The name, the notes and the members are in the list. Everything else is beside it, as it is.
        told = set()
        for key, value in p.items():
            told_by = one["name"] if key in ("0x3001", "0x0037", "0x0070", CONTACT(0x8005), CONTACT(0x8053)) else one["desc"] if key in ("0x1000", "0x3FD9", "0x6619") else None
            if key in MADE or key in (OWN_UID, COMMON(0x8540), *(CONTACT(n) for n in (0x8054, 0x8055, 0x804C, 0x8064))) or is_nothing(key, value, p):
                continue
            if key in one["kept"]:
                if why := different(one["kept"][key], value):
                    wrong.append((f"group {m['node']}", f"{key}: {why}"))
                if key in JUDGED and not says_nothing(key, value, {**p, "0x3001": titled or one["name"], "0x3A16": None}, notes):
                    told.add("group: " + (REST if WORDS.get(key, REST) in INTERNAL else WORDS[key]))
            elif not (told_by is not None and isinstance(value, str) and lines_of(re.sub("^\x01.", "", value, flags=re.S)).strip() == lines_of(told_by).strip() or key == "0x1080" and value == 514 or key == "0x3FDE" and value == 65001 or key == CONTACT(0x8006) and value == -1 or key.startswith(NOTED)):
                wrong.append((f"group {m['node']}", f"{key} = {str(value)[:60]!r} is nowhere"))
        counts.update(told)
        wanted = []
        for kind, what in members(m, {m["node"]}):
            what = (kind, what if kind == "card" else (lines_of(what[0]), what[2]))
            wanted += [what] if what not in wanted else []
        found = [("card", c.uid) if (c not in own or c in links) and ("card", c.uid) in wanted else ("address", name(c)) for c in (book.by_uid[u] for u in one["members"])]
        if found != wanted:
            wrong.append((f"group {m['node']}", f"the members are {found}, expected {wanted}"))
    return wrong, counts


# ---- A card that came from Thunderbird against the first one ----

def meaning(card):
    """Every line with its value and all it says about it. Only how the value is written, and the order of the lines, do not count."""
    said = collections.Counter()
    labels = {l.group.lower(): l.text for l in card.shown if l.group and l.name == "X-ABLABEL"}
    for l in card.shown:
        if l.name == "X-ABLABEL" and l.group or l.name == "N" and not l.value.strip(";"):
            continue
        params = sorted((k, v.lower() if k == "TYPE" else v) for k, v in l.params if k != "VALUE")
        value = l.value if l.name.startswith("X-") else ";".join(",".join(plain(x) for x in split(part, ",")) for part in split(l.value, ";")) if l.name in ("N", "ADR", "ORG", "NICKNAME", "CATEGORIES") else l.text
        said[(l.name, tuple(params), value, labels.get((l.group or "").lower()))] += 1
    return said


def compare_books(first, back):
    wrong = [("book", w) for w in back.wrong]
    for uid in first.by_uid.keys() | back.by_uid.keys():
        a, b = first.by_uid.get(uid), back.by_uid.get(uid)
        if not a or not b:
            wrong.append((uid, "it is only in one of the books"))
            continue
        x, y = meaning(a), meaning(b)
        # Without any order of preference Thunderbird takes the first address, so it is the preferred one.
        if not any(k == "PREF" for l in a.shown if l.name == "EMAIL" for k, _ in l.params):
            for said in (x, y):
                for k in [k for k in said if k[0] == "EMAIL" and ("PREF", "1") in k[1]]:
                    said[(k[0], tuple(q for q in k[1] if q != ("PREF", "1")), *k[2:])] += said.pop(k)
        wrong += [(uid, f"lost: {k}") for k in x - y] + [(uid, f"new: {k}") for k in y - x] + [(uid, w) for w in b.wrong]
        ignored = {"PopularityIndex"}
        wrong += [(uid, f"the row {k}: {a.rows.get(k)!r} and then {b.rows.get(k)!r}") for k in (a.rows.keys() | b.rows.keys()) - ignored if a.rows.get(k) != b.rows.get(k)]
        if a.changed != b.changed:
            wrong.append((uid, "the time of the last change"))
        if b.kept:
            wrong.append((uid, f"it has values that nobody gave it: {list(b.kept)}"))
    def as_it_was(one):
        """The texts of the first book are beside the list where they had to change."""
        kept = {k: v[1].decode("utf-16-le") for k, v in one["kept"].items()}
        if set(kept) - {"0x1000", "0x3001", "0x0037", "0x0070", CONTACT(0x8005), CONTACT(0x8053)}:
            return one
        return {**{k: v for k, v in one.items() if k != "kept"}, "name": kept.get("0x3001", one["name"]), "desc": lines_of(kept.get("0x1000", one["desc"]))}
    before, after = [{k: v for k, v in l.items() if k != "kept"} for l in first.lists], [as_it_was(l) for l in back.lists]
    if len(before) != len(after):
        wrong.append(("lists", f"{len(before)} and then {len(after)}"))
    wrong += [(a["uid"], f"{k}: {a[k]!r} and then {b.get(k)!r}") for a, b in zip(before, after) for k in a if a[k] != b.get(k)]
    return wrong


def random_cards(r, count):
    """Cards of every kind of line, of which the import has something to say."""
    words = ["Ann", "Bo Lee", "Æble", "漢字", "😀", "a;b", "a,b", "a\\b", "a\\nb", '"q"', "a: b", "x=y", "^n", "Jr.", "two\nlines", "w" * 90, "ends\\", "é", "1", "{x}", "50%"]

    def esc(text, part=False):
        text = text.replace("\\", "\\\\").replace(",", "\\,").replace("\n", "\\n")
        return text.replace(";", "\\;") if part else text

    def word():
        return r.choice(words) + (str(r.randrange(1000)) if r.random() < 0.5 else "")
    cards = []
    for i in range(count):
        lines = []

        def some(chance, *more):
            if r.random() < chance:
                lines.extend(more)

        def labelled(line):
            n = len(lines)
            lines.extend([f"item{n}.{line}", f"item{n}.X-ABLABEL:{esc(word())}"] if r.random() < 0.15 else [line])
        some(0.7, "N:" + ";".join(esc(word().replace("\n", " "), True) if r.random() < 0.6 else "" for _ in range(5)))
        some(0.3, "NICKNAME:" + ",".join(esc(word().replace(",", "")) for _ in range(r.randrange(1, 4))))
        some(0.4, "ORG:" + ";".join(esc(word().replace(";", ""), True) for _ in range(r.randrange(1, 4))))
        for name in ("TITLE", "ROLE", "NOTE", "TZ", "X-CUSTOM1", "X-CUSTOM2", "X-CUSTOM4", "X-PHONETIC-LAST-NAME"):
            some(0.25, f"{name}:{esc(word())}")
        for n in range(r.choice([0, 1, 2, 3, 5])):
            lines.append(f"EMAIL{';PREF=1' if n == 0 else ''}{r.choice(['', ';TYPE=work', ';TYPE=home'])}:c{i}.{n}@example.com")
        for _ in range(r.choice([0, 1, 2, 4, 9])):
            labelled(f"TEL{r.choice(['', *(';TYPE=' + t for t in 'work home cell pager fax work,fax home,fax car isdn textphone main-number,work x-assistant home,cell work,voice,x-desk'.split())])};VALUE=TEXT:+45 {r.randrange(10 ** 8)}")
        for _ in range(r.choice([0, 0, 1, 2])):
            kind = r.choice([";TYPE=work", ";TYPE=home", ""])
            if not any(l.partition(":")[0].endswith("ADR" + kind) for l in lines):
                labelled(f"ADR{kind}:" + ";".join(esc(word().replace("\n", " "), True) if r.random() < 0.7 or k == 2 else "" for k in range(7)))
        for _ in range(r.choice([0, 0, 1, 3])):
            labelled(f"URL;TYPE={r.choice(['work', 'home'])}:https://example.com/{r.randrange(10 ** 6)}?a=1\\,2;3")
        some(0.3, f"BDAY;VALUE=DATE:{r.choice(['', '--'])and '--' or r.randrange(1900, 2020)}{r.randrange(1, 13):02}{r.randrange(1, 29):02}")
        some(0.2, f"ANNIVERSARY;VALUE={r.choice(['DATE:19990102', 'TEXT:in the spring'])}")
        some(0.3, "CATEGORIES:" + ",".join(dict.fromkeys(esc(word().strip()).lower() for _ in range(r.randrange(1, 4)))))
        some(0.2, "GENDER:" + r.choice(["F", "M", "O", "F;woman"]))
        some(0.2, "LANG:da", "LANG:en")
        some(0.2, "IMPP:xmpp:a@example.com", "IMPP:sip:b@example.com")
        some(0.2, f"RELATED;TYPE=spouse;VALUE=TEXT:{esc(word())}")
        some(0.2, f"RELATED;TYPE=child;VALUE=TEXT:{esc(word())}", "RELATED;TYPE=friend:urn:uuid:7")
        some(0.2, f"HOBBY:{esc(word())}", "HOBBY;LEVEL=high:Golf")
        some(0.2, "PHOTO:data:image/png;base64\\,iVBORw0KGgo" + r.choice("AEIMQ") + "=")
        some(0.2, f"X-OWN-{r.randrange(3)};X-P={r.choice(['1', chr(34) + 'a;b' + chr(34)])}:{word().replace(chr(92), '').replace(chr(10), ' ')}")
        cards.append(pim_card(i, f"Card {i} {word()}", lines))
    return cards


def pim_card(i, name, lines):
    escaped = name.replace("\\", "\\\\").replace(",", "\\,").replace("\n", "\\n")
    return {"id": f"{i:08x}-0000-4000-8000-000000000000", "name": name, "lines": ["FN:" + escaped, *lines], "modified": 1700000000 + i}


# ---- Runs ----

def step(tests, folder, name, seed=None):
    environment = dict(os.environ, M2P_CONTACT_RUN=str(folder), **({"M2P_CONTACT_SEED": str(seed)} if seed is not None else {}))
    run = subprocess.run(["dotnet", "vstest", str(tests), f"/Tests:ContactExportRuns.{name}"], env=environment, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if run.returncode or "Passed" not in run.stdout:
        raise SystemExit(f"{name} did not run:\n{run.stdout[-3000:]}{run.stderr[-1000:]}")


def outlook(runner, tests, work, seeds):
    work.mkdir(parents=True)
    for seed in seeds:
        step(tests, work, "Make", seed)
    step(tests, work, "Export")
    found, items = [], 0
    for pst in sorted(work.glob("*.pst")):
        dump, _ = runner.dump(pst, work / "read")
        result = json.loads(pst.with_suffix(".json").read_text("utf-8"))
        told = collections.Counter()
        for one in result["books"]:
            wrong, counts = check_book(Book(work / one["book"]), dump, one["folder"])
            found += [(pst.stem, *w) for w in wrong]
            if not one.get("holds", True):
                found.append((pst.stem, "readback", "the program says that a right address book is not right"))
            if one["book"]:
                found += [(pst.stem, *w) for w in full_circle(runner, work, one["book"], work / one["book"], dump, one["folder"])]
            told += counts
            items += one["Contacts"] + one["Groups"]
        found += texts_told(pst.stem, result["report"], told)
        said = collections.Counter()
        for code, message, _ in result["report"]:
            m = re.fullmatch(r"(\d+) contact\(s\) with a value that Thunderbird has no place for: (.*)", message, re.S)
            if m and code == "contact-values-kept":
                said[m[2]] += int(m[1])
            m = re.fullmatch(r"(\d+) contact group\(s\) with a value that Thunderbird has no place for: (.*)", message, re.S)
            if m and code == "group-values-kept":
                said["group: " + m[2]] += int(m[1])
            m = re.fullmatch(r"(\d+) contact( group)?\(s\) with internal values that Outlook does not show either\. They are kept", message)
            if m and code == ("group-values-internal" if m[2] else "contact-values-internal"):
                said[("group: " if m[2] else "") + REST] += int(m[1])
        found += [(pst.stem, "report", f"{kind}: {said[kind]} told, {told[kind]} kept") for kind in sorted({w for word in ({*WORDS.values(), REST} - INTERNAL | {REST}) for w in (word, "group: " + word)}) if not told[kind] <= said[kind] <= told[kind] + (told[MAYBE] if kind == REST else 0)]
    return found, items


def random_lists(rng, cards):
    """Lists with all that Thunderbird can read wrongly in their texts, and some that say the same."""
    parts = ["a", "Board", "2024", "word", "\u00c6ble", "\u6f22\u5b57", "\U0001f600", " ", " ", " ", "  ", "\n", "\n\n", "\t", "\u00a0", "\u200b", "\u2028", ";", ",", "<", ">", "(", ")", "@", " @ ", "x@example.com", '"', "\\", "=?utf-8?q?a?=", ".", ":", "-", "'", "&", "|"]
    text = lambda most: "".join(rng.choice(parts) for _ in range(rng.randint(1, most)))
    long = lambda: " ".join(text(4) for _ in range(rng.choice([rng.randint(20, 70), rng.randint(150, 500)])))
    plain = lambda: " ".join(rng.choice(["Board", "of 2024.", "All: (a)", "one, two", "\u6f22\u5b57", "\U0001f600", "a-b", "it's", "[x]", "50%", "&", "R/D"]) for _ in range(rng.randint(1, 9)))
    lists = []
    for i in range(60):
        name = rng.choice([lambda: "Team", lambda: "team", lambda: "Team (2)", lambda: "One, two", lambda: "One; two", lambda: text(3), lambda: text(8), plain, plain, long])()
        about = rng.choice([lambda: "", lambda: "", lambda: "A note", lambda: "a note", lambda: "Team", lambda: text(4), lambda: text(12), plain, plain, long])()
        lists.append({"id": f"t{i}", "name": "T" + name if not name.strip() else name, "nick": f"n{i}", "desc": about if about.strip() else "", "members": [f"{rng.randrange(60):08x}-0000-4000-8000-000000000000"]})
    return {"cards": cards, "lists": lists}


def texts_told(name, report, wanted):
    told = collections.Counter()
    for code, message, _ in report:
        if code in TEXTS:
            told[code] += int(message.split()[0])
    return [(name, "report", f"{code}: {told[code]} told, {wanted[code]} are there") for code in TEXTS if told[code] != wanted[code]]


def full_circle(runner, work, name, book, dump, folder):
    """The book goes back into a PST with the program that a user has. Every value must be the one of the first PST."""
    profile = work / "circle" / name / "profile"
    pim.write_profile("contacts", {"cards": [], "lists": []}, profile)
    shutil.copy(book, profile / "abook.sqlite")
    _, report, psts = runner.convert(work / "circle" / name / "convert", profile=profile)
    if len(psts) != 1:
        return [("circle", f"{len(psts)} PSTs")]
    if unlike := sum(i["code"] in ("readback-mismatch", "item-value-missing") for i in (report or {}).get("issues", [{"code": "readback-mismatch"}])):
        return [("circle", f"{unlike} times the program says itself that the PST is not right")]
    back, _ = runner.dump(psts[0], work / "read")
    before = [m for m in dump["messages"] if m["folder"][-1] == folder and m["class"].startswith(("IPM.Contact", "IPM.DistList"))]
    before.sort(key=lambda m: m["class"].startswith("IPM.DistList"))
    after = [m for m in back["messages"] if m["class"].startswith(("IPM.Contact", "IPM.DistList"))]
    if len(before) != len(after):
        return [("circle", f"{len(before)} items, and then {len(after)}")]
    # The members have the numbers of the new PST, and a list in a list was opened. check_book looks at them.
    members = {CONTACT(n) for n in (0x8054, 0x8055, 0x804C, 0x8064)}
    wrong = []

    def files(m):
        """The picture is written first. The import has no time for it, because a card has none."""
        return sorted((f["props"].get("0x3707") or "", content(f), *(f["props"].get(k) for k in ("0x3007", "0x3008") if not f["props"].get("0x7FFF"))) for f in m["attachments"])
    for a, b in zip(before, after):
        before_props = a["props"]

        def values(m):
            # MS-OXOCFG 2.2.7.1.3: Outlook shows only fields that are in a definition, so the import makes one for its own. It writes no [ ] _ # in their names.
            noted = any(k.startswith(NOTED) for k in before_props)
            return {" ".join(re.sub(r"[\[\]_#]", " ", k).split()) if k.startswith(NOTED) else k: v for k, v in m["props"].items() if k not in MADE and k != OWN_UID and k not in members and v != [] and not is_nothing(k, v, m["props"])
                    and not (k == COMMON(0x8540) and noted and k not in before_props)}
        x, y = values(a), values(b)
        # A list of fields that lacked one of ours has it now, behind those that it had.
        before_list, after_list = own_kinds(x), own_kinds(y)
        if before_list and list(after_list.items())[:len(before_list)] == list(before_list.items()) and all(n.startswith("Thunderbird: ") for n in list(after_list)[len(before_list):]):
            y[COMMON(0x8540)] = x[COMMON(0x8540)]
        for side in (x, y):         # Only our import writes these, and a card has one kind of line end.
            for key in side:
                if key.startswith(NOTED) and isinstance(side[key], str):
                    side[key] = side[key].replace("\r\n", "\n").replace("\n", "\r\n").strip()
        for side in (x, y):         # one line of a card each, however many of them a field has
            for key in sorted(k for k in side if k.startswith(NOTED) and re.search(r" details( \d+)?$", k)):
                value = side.pop(key)
                side.setdefault("details", []).extend(value.split("\r\n") if isinstance(value, str) else [value])
        for key in sorted(x.keys() | y.keys()):
            if x.get(key) != y.get(key) and not (key not in x and (key, y[key]) in (("0x1080", 512), ("0x1080", 514), ("0x3FDE", 65001))):
                wrong.append((f"circle {a['node']}", f"{key} = {str(x.get(key))[:70]!r}, and then {str(y.get(key))[:70]!r}"))
        if a["class"] != b["class"] or a["class"].startswith("IPM.Contact") and files(a) != files(b):
            wrong.append((f"circle {a['node']}", "the class or the files"))
    return wrong


def thunderbird(runner, tests, work, books):
    work.mkdir(parents=True)
    run = work / "run"
    run.mkdir()
    for name, book in books.items():
        pim.write_profile("contacts", book, work / name / "profile")
        _, _, psts = runner.convert(work / name / "convert", profile=work / name / "profile")
        if len(psts) != 1:
            return [(name, "run", "no PST")], 0
        shutil.copy(psts[0], run / f"{name}.pst")
    step(tests, run, "Export")
    found, items = [], 0
    for name, book in books.items():
        result = json.loads((run / f"{name}.json").read_text("utf-8"))
        made = [b for b in result["books"] if b["book"]]
        if len(made) != 1:
            found.append((name, "run", f"{len(made)} books"))
            continue
        if not made[0].get("holds", True):
            found.append((name, "readback", "the program says that a right address book is not right"))
        first, back = Book_of_source(work / name / "profile" / "abook.sqlite"), Book(run / made[0]["book"])
        found += [(name, *w) for w in compare_books(first, back)]
        found += [(name, "lists", w) for w in twins(back)]
        wanted = collections.Counter()
        for l, now in zip(book.get("lists", []), back.lists):
            found += [(name, "lists", w) for w in texts_wrong(l["name"], l.get("desc") or "", now, wanted)]
        found += texts_told(name, result["report"], wanted)
        found += [(name, "report", " ".join(r)) for r in result["report"] if r[0] not in TEXTS]
        items += len(book["cards"]) + len(book.get("lists", []))
    return found, items


class Book_of_source(Book):
    """The first book has other tables and a UID in another place, so only its content is read."""
    def __init__(self, path):
        db = sqlite3.connect(path)
        rows = collections.OrderedDict()
        for card, name, value in db.execute("SELECT card, name, value FROM properties ORDER BY rowid"):
            rows.setdefault(card, []).append((name, value))
        self.wrong, self.cards = [], [Card(uid, r) for uid, r in rows.items()]
        self.by_uid = {c.uid: c for c in self.cards}
        self.lists = [dict(zip(("uid", "name", "nick", "desc"), r)) for r in db.execute("SELECT uid, name, nickName, description FROM lists ORDER BY rowid")]
        for one in self.lists:
            one["members"] = [c for (c,) in db.execute("SELECT card FROM list_cards WHERE list=? ORDER BY rowid", (one["uid"],))]
        db.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--cli")
    parser.add_argument("--validator", required=True)
    parser.add_argument("--tests")
    parser.add_argument("--seeds", type=int, default=5)
    parser.add_argument("--first", type=int, default=1)
    parser.add_argument("--check", nargs=3)
    parser.add_argument("--work", help="a new folder for the files of the run, which stay there")
    options = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    runner = tools.Tools(options.cli or options.validator, options.validator)
    with tempfile.TemporaryDirectory(prefix="contacts-", ignore_cleanup_errors=True) as temp:
        work = Path(options.work or temp)
        if options.check:
            pst, book, folder = options.check
            dump, _ = runner.dump(Path(pst), work)
            found, counts = check_book(Book(book), dump, folder)
            if options.cli:
                found += full_circle(runner, work, "check", book, dump, folder)
            print(json.dumps(counts, indent=1))
            items = len(dump["messages"])
        else:
            import pim_cases
            seeds = range(options.first, options.first + options.seeds)
            found, items = outlook(runner, options.tests, work / "outlook", seeds)
            books = {f"random{s}": {"cards": random_cards(random.Random(s), 60), "lists": [{"id": f"l{s}", "name": "List; one", "nick": "n", "desc": "a\nb", "members": [f"{i:08x}-0000-4000-8000-000000000000" for i in (5, 3, 9)]}]} for s in seeds}
            books |= {f"texts{s}": random_lists(random.Random(s), books[f"random{s}"]["cards"]) for s in seeds}
            books["cases"] = {"cards": pim_cases.CARDS, "lists": pim_cases.LISTS}
            more, count = thunderbird(runner, options.tests, work / "thunderbird", books)
            found, items = found + more, items + count
    for one in found[:200]:
        print("FAIL " + " | ".join(map(str, one)))
    print(f"{items} items, {len(found)} differences")
    return 1 if found or not items else 0


if __name__ == "__main__":
    sys.exit(main())
