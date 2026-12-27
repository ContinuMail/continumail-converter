# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Makes a case from a number. The same number and the same VERSION give the same case, on every computer.

A case is plain JSON. All names are made up, and all addresses are in example.com, example.org and example.net.
"""

import datetime
import random

import mailgen
import pimgen
import recur

VERSION = 4                 # raise it when the same seed gives another case
FAMILIES = {"mail": 30, "mime": 25, "pim": 25, "search": 6, "odd": 6, "damage": 14}

WORDS = ("invoice meeting plan report budget holiday garden ticket boat letter winter morning coffee table contract answer question number "
         "window river paper music kitchen station bridge office travel lunch project market").split()
OTHER = ["blåbærgrød på øen", "Größe und Maße", "déjà vu à Noël", "Ελληνικά γράμματα", "Привет, мир", "こんにちは世界", "中文测试", "สวัสดี", "مرحبا بالعالم", "שלום עולם",
         "👍🏽 family 👨‍👩‍👧", "cafe\u0301", "ﬁ ligature", "¼ € “quotes” – dash", "zero\u200bwidth", "no\u00a0break"]
NAMES = ["Anna Example", "Bo Example", "Åse Ørsted", "José García", "Li Wei 李伟", "O'Brien, Pat", 'Kim "KJ" Jensen', "Dr. Eva (Home)", "Ünal Şahin", "Smith; Jones", "", "x@example.net"]
HOSTS = ["example.com", "example.org", "example.net", "mail.example.com"]
FOLDERS = ["Inbox", "Sent", "Archive", "Projects", "2024", "Q1.2025", "Rechnungen", "Æbler og Øl", "日本語", "Party 🎉", "a+b", "C#", "Q1/Q2", "with 'quote'", "CON", "end.", "x" * 70,
           "Spam & co", "[Gmail]", "100%", "semi;colon", "Drafts", "Trash", "e\u0301cole"]
FILES = ["report.pdf", "photo.jpg", "data", "Årsrapport 2025.docx", "資料.xlsx", "a b c.txt", 'quote".txt', "semi;colon.csv", "very " * 12 + "long name.bin", "UPPER.PDF",
         "two.dots.tar.gz", "emoji 🎉.png", "comma,name.txt", "e\u0301.txt", "archive.zip"]
TYPES = ["application/octet-stream", "application/pdf", "image/jpeg", "application/zip", "text/csv", "application/vnd.ms-excel", "audio/mpeg"]
CHARSETS = ["utf-8", "utf-8", "utf-8", "iso-8859-1", "windows-1252", "iso-8859-15", "koi8-r", "iso-2022-jp", "shift_jis", "gb18030", "windows-1256", "iso-8859-7", "us-ascii", "big5", "euc-kr"]
ZONES = [0, 60, 120, -300, -480, 330, 345, 540, 570, -210, 840, -720, 780]
CALENDAR_ZONES = ["Europe/Copenhagen", "America/New_York", "Asia/Tokyo", "UTC", "Asia/Kolkata", "Europe/London", "America/Los_Angeles", "Australia/Sydney", "floating"]
TAGS = [["$label1", "Important", "#FF0000"], ["$label2", "Work", "#FF9900"], ["$label3", "Personal", "#009900"], ["projekt_x", "Projekt X", "#12AB34"], ["grøn", "Grøn mad", "#00FF00"],
        ["comma", "A, B", "#0000AA"], ["emoji", "🎉 party", "#C00080"], ["long", "L" * 60, "#888888"]]


class Maker:
    def __init__(self, seed, family):
        self.r, self.family, self.count = random.Random(f"{VERSION}/{family}/{seed}"), family, 0

    def chance(self, p):
        return self.r.random() < p

    def pick(self, items):
        return items[self.r.randrange(len(items))]

    def token(self, letter):
        self.count += 1
        return f"{letter}{self.count}x"

    def words(self, low=1, high=6, other=0.35):
        out = [self.pick(WORDS) for _ in range(self.r.randint(low, high))]
        if self.chance(other):
            out.insert(self.r.randint(0, len(out)), self.pick(OTHER))
        return " ".join(out)

    def person(self, name=None):
        return [self.pick(NAMES), f"{name or self.pick(WORDS) + str(self.r.randrange(90))}@{self.pick(HOSTS)}"]

    # --- Mail -------------------------------------------------------------------------------------

    def paragraphs(self, flowed=False):
        special = ["", "From the beginning", ">From quoted", "> quoted text", ".", "..", "a\tb", "  indented", "=20 is not a space", "http://example.com/?a=1&b=2", "<b>not html</b>", "&amp;", "--",
                   "-- ", "trailing  ", "x" * 300, "word " * 60 + "end"]
        out = [self.words(2, 14)]
        for _ in range(self.r.randint(0, 5)):
            out.append(self.pick(special) if self.chance(0.4) else self.words(1, 25))
        if flowed:
            out = [line if line == "-- " else line.rstrip(" ") for line in out]
        return out

    def charset(self, texts):
        for _ in range(4):
            name = self.pick(CHARSETS)
            try:
                if all(t.encode(mailgen.codec(name)).decode(mailgen.codec(name)) == t and (name != "big5" or not any("\u3040" <= c < "\u3100" for c in t)) for t in texts):
                    return name
            except UnicodeError:
                continue
        return "utf-8"

    def plain(self):
        flowed = self.chance(0.2)
        text = self.paragraphs(flowed)
        part = {"k": "text", "sub": "plain", "text": text, "cs": self.charset(text), "cte": self.pick(["7bit", "8bit", "quoted-printable", "base64"])}
        if part["cs"] == "iso-2022-jp":
            part["cte"] = self.pick(["7bit", "base64"])
        if flowed:
            part["flowed"] = self.chance(0.4)
            part["cs"] = self.pick(["utf-8", part["cs"]]) if part["cs"] != "iso-2022-jp" else "utf-8"
        return part

    def html(self, pictures=()):
        text = [line for line in self.paragraphs() if line.strip()] or ["text"]
        part = {"k": "text", "sub": "html", "text": text, "cs": self.charset(text), "cte": self.pick(["8bit", "quoted-printable", "base64"]),
                "shape": self.pick(["bare", "table", "comment", "page"]), "form": self.pick(["plain", "plain", "entities", "hex"])}
        if part["cs"] == "iso-2022-jp":
            part["cs"] = "utf-8"
        if pictures:
            part["show"] = list(pictures)
        return part

    def file(self):
        size = self.pick([0, 1, 2, 3, 57, 100, 1000, 4096, 8176, 8177, 9000, 70000])
        part = {"k": "file", "name": self.pick(FILES) if self.chance(0.93) else None, "type": self.pick(TYPES), "data": {"seed": self.r.randrange(1 << 30), "size": size},
                "nameform": self.pick(["auto", "auto", "2047", "split", "8bit"]), "cte": self.pick(["base64", "base64", "quoted-printable"]), "disp": self.pick(["attachment"] * 5 + ["inline"])}
        if self.chance(0.15):
            part.update(data={"text": "\r\n".join(self.paragraphs()) + "\r\n"}, type="text/csv", cte=self.pick(["8bit", "base64", "quoted-printable"]))
        return part

    def picture(self, cid):
        return {"k": "file", "name": self.pick(["image001.png", "logo.png", f"{cid.split('@')[0]}.png"]), "type": "image/png", "data": {"png": self.r.randrange(1 << 20)}, "disp": self.pick(["inline", "inline", "attachment"]), "cid": cid}

    def multi(self, sub, *parts):
        out = {"k": "multi", "sub": sub, "parts": list(parts)}
        if self.chance(0.15):
            out["boundary"] = self.pick(["odd", "short"])
        return out

    def body(self, depth=0):
        choice = self.r.random()
        if choice < 0.35:
            core = self.plain()
        elif choice < 0.5:
            core = self.html()
        elif choice < 0.72:
            core = self.multi("alternative", self.plain(), self.html())
        else:
            cids = [f"{self.token('pic')}@example.com" for _ in range(self.r.randint(1, 3))]
            related = self.multi("related", self.html(cids), *(self.picture(cid) for cid in cids))
            core = self.multi("alternative", self.plain(), related) if self.chance(0.6) else related
        if self.chance(0.75 if self.family == "mime" else 0.3):
            parts = [core]
            for _ in range(self.r.randint(1, 4 if self.family == "mime" else 2)):
                kind = self.r.random()
                if kind < 0.65:
                    parts.append(self.file())
                elif kind < 0.8:
                    parts.append(self.plain())
                elif depth < 3:
                    parts.append({"k": "mail", "mail": self.mail(depth + 1), "marked": self.chance(0.7)})
            core = self.multi("mixed", *parts)
            if self.chance(0.12):
                core = self.multi("mixed", core, self.file())
        return core

    def date(self):
        moment = self.r.randint(631152000, 1798761600)          # 1990 to 2026
        out = {"s": moment, "z": self.pick(ZONES)}
        if self.chance(0.3):
            out["f"] = self.pick(["no-weekday", "one-digit", "comment", "two-digit-year", "no-seconds", "folded", "weekday-space", "zone:GMT", "zone:EST", "zone:PDT", "zone:UT", "zone:-0000"])
            if out["f"].startswith("zone:"):
                out["z"] = {"EST": -300, "PDT": -420}.get(out["f"][5:], 0)
            if out["f"] == "two-digit-year":
                out["s"] = self.r.randint(946684800, 1798761600)
        return out

    def mail(self, depth=0):
        token = self.token("m")
        r = {"id": token, "msgid": f"<{token}.{self.r.randrange(10**6)}@{self.pick(HOSTS)}>", "from": [self.person(token)], "to": [self.person() for _ in range(self.r.randint(1, 3))],
             "subject": f"{token} {self.words()}", "date": self.date(), "body": self.body(depth)}
        if self.chance(0.08):
            r["subject"] = self.pick(["Re: ", "RE: ", "Fwd: ", "SV: ", "AW: "]) + r["subject"]
        if self.chance(0.04):
            r["subject"] += " " + self.words(40, 60)
        if self.chance(0.2):
            r["subjectform"] = self.pick(["b", "q"])
        for key, p in (("cc", 0.25), ("bcc", 0.08), ("replyto", 0.12)):
            if self.chance(p):
                r[key] = [self.person() for _ in range(self.r.randint(1, 3))]
        if self.chance(0.05):
            r["sender"] = self.person()
        if self.chance(0.02):
            r["from"].append(self.person())
        if self.chance(0.03):
            del r["to"]
        if self.chance(0.03):
            del r["date"]
        if self.chance(0.03):
            del r["msgid"]
        if self.chance(0.5) and "date" in r:
            r["received"] = [{"s": r["date"]["s"] + self.r.randint(0, 4000), "z": self.pick(ZONES)}]
            if self.chance(0.4):
                r["received"].append({"s": r["date"]["s"] + 1, "z": 0})
        if self.chance(0.25):
            r["refs"] = [f"<ref{i}.{self.r.randrange(10**5)}@example.net>" for i in range(self.r.randint(1, 12))]
            r["inreplyto"] = r["refs"][-1]
        extra = []
        if self.chance(0.08):
            extra.append(["X-Priority", self.pick(["1 (Highest)", "2 (High)", "3 (Normal)", "4 (Low)", "5 (Lowest)"])])
        if self.chance(0.05):
            extra.append(["Sensitivity", self.pick(["Personal", "Private", "Company-Confidential"])])
        if self.chance(0.05):
            extra.append(["Disposition-Notification-To", r["from"][0][1]])
        if self.chance(0.3):
            extra.append([self.pick(["X-Mailer", "List-Id", "X-Spam-Status", "User-Agent", "X-Long"]), self.words(1, 30, 0)])
        if extra:
            r["extra"] = extra
        if self.chance(0.1):
            r["lower"] = True
        if depth == 0:
            r["state"] = self.state()
            if self.chance(0.6):
                r["inline"] = True
        return r

    def state(self):
        out = {}
        for key, p in (("read", 0.6), ("star", 0.15), ("replied", 0.12), ("forwarded", 0.08)):
            if self.chance(p):
                out[key] = 1
        if self.chance(0.25) and self.tags:
            out["tags"] = self.r.sample([t[0] for t in self.tags], self.r.randint(1, min(3, len(self.tags))))
        if self.chance(0.06):
            out["deleted"] = 1
        if self.chance(0.06):
            out["junk"] = 1
        return out

    def folders(self, count, mails):
        names, paths = self.r.sample(FOLDERS, count), []
        for name in names:
            parent = self.pick(paths) if paths and self.chance(0.4) and len(paths[-1]) < 5 else []
            paths.append([*parent, name])
        share = [self.r.randint(0, mails) for _ in paths]
        out = []
        for path, n in zip(paths, share):
            folder = {"path": path, "mails": [self.mail() for _ in range(n)]}
            if self.chance(0.2):
                folder["store"] = "maildir"
            elif self.chance(0.12):
                folder["lf"] = True
            out.append(folder)
        # A folder is one file for each mail or one file for all. A profile has the same kind for a whole account.
        kind = out[0].get("store")
        for folder in out:
            folder.pop("store", None)
            if kind:
                folder["store"] = kind
                folder.pop("lf", None)
        if not any(f["mails"] for f in out):
            out[0]["mails"] = [self.mail()]
        return out

    def accounts(self, folders, mails):
        out = [{"id": "account1", "type": "none", "host": "Local Folders", "folders": self.folders(folders, mails)}]
        if self.chance(0.35):
            out.append({"id": "account2", "type": self.pick(["imap", "pop3"]), "host": "mail.example.com", "email": "alice@example.com", "folders": self.folders(self.r.randint(1, 2), mails)})
        return out

    # --- Calendar and contacts --------------------------------------------------------------------

    def rule(self, start, allday=False):
        """(rule, first date). The first date always fits the rule."""
        freq = self.pick(["DAILY", "WEEKLY", "WEEKLY", "MONTHLY", "MONTHLY", "YEARLY"])
        rule = {"freq": freq}
        if self.chance(0.4):
            rule["interval"] = self.r.randint(2, 4)
        if freq == "WEEKLY" and self.chance(0.6):
            rule["byday"] = self.r.sample(recur.WEEKDAYS, self.r.randint(1, 4))
        if freq == "DAILY" and self.chance(0.2):
            rule = {"freq": "WEEKLY", "byday": recur.WEEKDAYS[:5]}
        if freq == "MONTHLY":
            kind = self.r.random()
            if kind < 0.35:
                rule["byday"] = [self.pick(["1", "2", "3", "4", "-1"]) + self.pick(recur.WEEKDAYS)]
            elif kind < 0.6:
                rule["bymonthday"] = [self.r.randint(1, 28)]
            elif kind < 0.7:
                rule["bymonthday"] = [-1]
            elif kind < 0.8:
                rule["bymonthday"] = [1, 15]
            elif kind < 0.9:
                rule["bymonthday"] = [31]
        if freq == "YEARLY" and self.chance(0.4):
            rule.update(bymonth=[self.r.randint(1, 12)], byday=[self.pick(["1", "2", "3", "-1"]) + self.pick(recur.WEEKDAYS)])
        midnight = start.replace(hour=0, minute=0, second=0)
        for n in range(3000):
            day = midnight + n * recur.DAY
            if recur.fits(rule, day, day):
                start = start + n * recur.DAY
                break
        end = self.r.random()
        if end < 0.6:
            rule["count"] = self.r.randint(1, 5 if freq == "YEARLY" else 25)
        elif end < 0.85:
            until = start + datetime.timedelta(days=self.r.randint(20, 900))
            rule["until"] = until.strftime("%Y%m%d") + ("" if allday else "T235959Z")
        return rule, start

    def times(self):
        return self.r.randint(1577836800, 1798761600)

    def item(self, letter):
        token = self.token(letter)
        r = {"id": token, "title": f"{token} {self.words(1, 5)}", "created": self.times(), "modified": self.times()}
        if self.chance(0.5):
            r["desc"] = "\n".join(self.paragraphs()).rstrip()
        if self.chance(0.4):
            r["loc"] = self.words(1, 4)
        if self.chance(0.3):
            r["cats"] = self.r.sample(["Work", "Family", "Børn", "Travel", "Ümlaut", "Holiday"], self.r.randint(1, 3))
        for key, p, values in (("prio", 0.25, [1, 3, 5, 7, 9]), ("cls", 0.2, ["PUBLIC", "PRIVATE", "CONFIDENTIAL"]), ("url", 0.15, ["https://example.com/a?b=1&c=%20d", "http://example.org/x"])):
            if self.chance(p):
                r[key] = self.pick(values)
        if self.chance(0.15):
            r["x"] = [["X-CUSTOM-NOTE", self.words(1, 4) + " " + token]]
        if self.chance(0.15):
            r["own"] = {name: self.pick(values) for name, values in (("Paid", [True, False]), ("Unpaid", [False]), ("Count", [0, 7]))}
        if self.chance(0.12):
            r["files"] = [{"name": self.pick(["plan.pdf", "billede å.png", "a b.txt"]), "data": {"seed": self.r.randrange(1 << 30), "size": self.pick([1, 100, 5000])}}]
        if self.chance(0.1):
            r["links"] = [self.pick(["https://example.com/my%20plan.pdf?sig=a%2Bb", "https://example.org/doc"])]
        return r

    def event(self):
        e = self.item("e")
        start = datetime.datetime(self.r.randint(2020, 2029), self.r.randint(1, 12), self.r.randint(1, 28), self.r.randint(6, 20), self.pick([0, 0, 15, 30, 7]))
        if self.chance(0.2):
            e["allday"], start = True, start.replace(hour=0, minute=0)
            length = datetime.timedelta(days=self.pick([1, 1, 2, 7]))
        else:
            e["tz"] = self.pick(CALENDAR_ZONES)
            length = datetime.timedelta(minutes=self.pick([0, 15, 30, 60, 90, 600]))
        if self.chance(0.4):
            e["rule"], start = self.rule(start, e.get("allday"))
            if e["rule"]["freq"] == "DAILY":
                length = min(length, datetime.timedelta(days=1))
        form = "%Y%m%d" if e.get("allday") else "%Y%m%dT%H%M%S"
        if not e.get("rule") and not e.get("allday") and self.chance(0.08):
            start += datetime.timedelta(seconds=self.r.randint(1, 59))
        e["start"], e["end"] = start.strftime(form), (start + length).strftime(form)
        if e.get("rule"):
            dates = recur.expand(e["rule"], start, datetime.datetime(2031, 1, 1), e.get("tz", "UTC"))
            if len(dates) > 3 and self.chance(0.4):
                e["deleted"] = [d.strftime(form) for d in sorted(self.r.sample(dates[1:-1], min(2, len(dates) - 2)))]
            if len(dates) > 5 and self.chance(0.35) and not e.get("allday"):
                left = [d for d in dates[1:-1] if d.strftime(form) not in e.get("deleted", [])]
                if left:
                    day = self.pick(left)
                    e["changed"] = [{"day": day.strftime(form), "start": (day + datetime.timedelta(minutes=self.pick([0, 30, -45, 60]))).strftime(form),
                                     "title": e["title"] if self.chance(0.4) else e["id"] + " moved"}]
        if self.chance(0.4):
            e["alarms"] = [{"s": -self.pick([0, 300, 900, 3600, 86400, 604800])} for _ in range(1 if self.chance(0.8) else 2)]
        if self.chance(0.3):
            e["org"] = {"name": self.pick(NAMES[:4]), "mail": "alice@example.com"}
            e["att"] = [{"name": self.pick(NAMES[:4]), "mail": f"{self.pick(WORDS)}{i}@example.org", "part": self.pick(["ACCEPTED", "DECLINED", "TENTATIVE", "NEEDS-ACTION"]),
                         "role": self.pick(["REQ-PARTICIPANT", "OPT-PARTICIPANT", "CHAIR"])} for i in range(self.r.randint(1, 4))]
            if self.chance(0.15):
                e["att"].append({"name": "Room Seven", "uri": "urn:uuid:11111111-2222-4333-8444-555555555555", "part": "ACCEPTED"})
        if self.chance(0.2):
            e["transp"] = self.pick(["TRANSPARENT", "OPAQUE"])
        if self.chance(0.15):
            e["status"] = self.pick(["CONFIRMED", "TENTATIVE", "CANCELLED"])
        return e

    def task(self):
        t = self.item("t")
        zone = self.pick(CALENDAR_ZONES[:6])
        start = datetime.datetime(self.r.randint(2020, 2029), self.r.randint(1, 12), self.r.randint(1, 28), self.r.randint(0, 23), self.pick([0, 30]))
        if self.chance(0.6):
            t["due"], t["tz"] = (start + datetime.timedelta(days=self.r.randint(0, 20))).strftime("%Y%m%dT%H%M%S"), zone
        if self.chance(0.4):
            t["start"], t["tz"] = start.strftime("%Y%m%dT%H%M%S"), zone
        if self.chance(0.25):
            t["done"] = start.strftime("%Y%m%dT%H%M%S")
            if self.chance(0.7):
                t["status"] = "COMPLETED"
        elif self.chance(0.4):
            t["percent"] = self.pick([10, 50, 99, 100])
            t["status"] = "COMPLETED" if t["percent"] == 100 else "IN-PROCESS"
        elif self.chance(0.15):
            t["status"] = self.pick(["NEEDS-ACTION", "CANCELLED"])
        if self.chance(0.25) and t.get("due"):
            t["alarms"] = [{"abs": start.strftime("%Y%m%dT%H%M%SZ")} if self.chance(0.5) else {"s": -900, "end": True}]
        if (t.get("due") or t.get("start")) and t.get("status") != "CANCELLED" and self.chance(0.4):
            self.repeat(t)
        if self.chance(0.1):
            t["created"] = None
        return t

    def repeat(self, t):
        """A repeated task, with some of its dates ticked off one by one, or finished as a whole."""
        keys = [k for k in ("start", "due") if t.get(k)]
        first = pimgen.clock(t[keys[0]])
        t["rule"], moved = self.rule(first)
        for k in keys:
            t[k] = (pimgen.clock(t[k]) + (moved - first)).strftime("%Y%m%dT%H%M%S")
        if t.get("alarms"):
            t["alarms"] = [{"s": -900, "end": True}]
        if not pimgen.is_done(t) and self.chance(0.7):
            dates = recur.expand(t["rule"], moved, datetime.datetime(2031, 1, 1), t["tz"])[:8]
            some = dates[:self.r.randint(1, 3)] if self.chance(0.6) else dates if self.chance(0.2) else self.r.sample(dates, min(len(dates), 2))
            t["ticked"] = [d.strftime("%Y%m%dT%H%M%S") for d in sorted(some)]

    def card(self):
        token = self.token("k")
        first, last = self.pick(["Anna", "Bo", "Åse", "José", "Li", "Мария"]), f"{token} {self.pick(['Example', 'Ørsted', 'van der Berg', 'García', '李'])}"
        c = {"id": token, "fn": f"{first} {last}", "n": [last, first, "", "", ""], "modified": self.times()}
        if self.chance(0.15):
            c["n"][2:] = ["Q.", "Dr.", "Jr."]
        if self.chance(0.8):
            c["mails"] = [f"{token}.{i}@example.com" for i in range(self.r.randint(1, 5 if self.chance(0.3) else 2))]
            if self.chance(0.6):        # as a server or a file gives them. Without this, only the first has PREF=1, as from the window of Thunderbird
                c["mailKinds"] = [self.pick(["", "TYPE=HOME", "TYPE=WORK", "TYPE=HOME;PREF=1", "PREF=2;TYPE=WORK", "PREF=1", "PREF=3"]) for _ in c["mails"]]
        if self.chance(0.6):
            c["phones"] = [[self.pick(["work", "home", "cell", "fax", "pager"]), f"+45 {self.r.randrange(10**7, 10**8)}"] for _ in range(self.r.randint(1, 4))]
        if self.chance(0.4):
            c["addresses"] = [[kind, [f"{self.pick(WORDS)} {self.r.randrange(200)}", self.pick(["København", "Berlin", "東京"]), self.pick(["", "CA"]), str(self.r.randrange(1000, 9999)), self.pick(["Danmark", "Japan"])]]
                              for kind in self.r.sample(["work", "home"], self.r.randint(1, 2))]
        for key, p, value in (("org", 0.4, ["Acme; Sons", "Salg"]), ("title", 0.3, "Chef, senior"), ("nick", 0.2, "Nick Ø"), ("note", 0.3, "Line one\nLine two, æ; \\ end"), ("birthday", 0.3, None), ("anniversary", 0.15, None),
                              ("role", 0.1, "Rådgiver"), ("tz", 0.1, "Europe/Copenhagen"), ("custom", 0.15, ["c-one", "c-two", "c-three", "c-four"]), ("cats", 0.2, ["Friends", "Kør"])):
            if self.chance(p):
                c[key] = value or f"{self.r.randint(1930, 2020)}{self.r.randint(1, 12):02}{self.r.randint(1, 28):02}"
        if self.chance(0.25):
            c["urls"] = [[self.pick(["work", "home"]), f"https://{token}.example.com/å?x=1".replace("å", "a%20b")]]
        if self.chance(0.12):
            c["x"] = [["X-SOMETHING", "value " + token]]
        if self.chance(0.15):
            c["photo"] = {"png": self.r.randrange(1 << 20)}
        return c

    def pim(self, case, size):
        case["calendars"] = [{"id": f"cal{i}", "name": name, "events": [self.event() for _ in range(self.r.randint(1, size))], "tasks": [self.task() for _ in range(self.r.randint(0, size // 2))]}
                             for i, name in enumerate(self.r.sample(["Home", "Arbejde", "Skole Ø", "Team 🎉"], self.r.randint(1, 2)), 1)]
        books = [("pab", "abook.sqlite", "Personal Address Book"), ("userKey1", "abook-1.sqlite", "Kunder Æ")]
        case["books"] = [{"key": key, "file": file, "name": name, "cards": [self.card() for _ in range(self.r.randint(1, size))]} for key, file, name in books[:self.r.randint(1, 2)]]
        for book in case["books"]:
            if self.chance(0.5):
                token = self.token("g")
                book["lists"] = [{"id": token, "name": f"{token} list", "nick": "", "members": [c["id"] for c in self.r.sample(book["cards"], self.r.randint(1, len(book["cards"])))]}]

    def search(self, case):
        terms = ["(status,is,read)", "(status,isn't,read)", "(status,is,flagged)", "(status,is,replied)", "(priority,is,Normal)", "(priority,is higher than,Normal)", "(tag,contains,{tag})",
                 "(subject,contains,grød)", "(from,contains,anna)", '(subject,contains,"a (b) \\"c\\"")', "(date,is after,01-Mar-2024)", "(age in days,is less than,3)"]
        case["searches"] = []
        for _ in range(self.r.randint(1, 4)):
            token, account = self.token("s"), case["accounts"][0]
            join = self.pick(["AND", "OR"])
            text = " ".join(f"{join} {t}" for t in self.r.sample(terms, self.r.randint(1, 3))).replace("{tag}", self.pick(self.tags)[0] if self.tags else "$label1")
            scope = self.r.sample(account["folders"], self.r.randint(1, len(account["folders"])))
            case["searches"].append({"name": f"{token} {self.pick(['ulæste', 'big', 'team'])}", "account": account["id"], "terms": text, "scope": [[account["id"], f["path"]] for f in scope]})


def odd(m, case):
    """Things that the mail family leaves out on purpose, because they are rare or known to be difficult."""
    for account in case["accounts"]:
        for folder in account["folders"]:
            if m.chance(0.3):
                folder["msf"] = False
            for mail in folder["mails"]:
                what = m.r.random()
                if what < 0.2:
                    mail["date"] = {"s": m.times(), "z": 60, "f": m.pick(["leap-second", "clock-spaces", "zone:CEST", "zone:BST", "zone:+01:00", "zone:GMT+0100"])}
                    if mail["date"]["f"].startswith("zone:"):
                        mail["date"]["z"] = {"zone:CEST": 120}.get(mail["date"]["f"], 60)
                    mail.pop("received", None)
                elif what < 0.3:
                    mail["subject"] = m.pick(["", "  spaces  ", "x" * 1200, "tab\there", "=?utf-8?Q?=66ake?= word", "a" * 254, "emoji " + "🎉" * 130])
                elif what < 0.4 and len(folder["mails"]) > 1:
                    mail["msgid"] = folder["mails"][0].get("msgid") or "<same@example.com>"
                elif what < 0.5:
                    mail["body"] = {"k": "text", "sub": "plain", "text": [""], "bare": True, "cs": "us-ascii", "cte": "7bit", "last": False}
                elif what < 0.55:
                    # Kana in Big5: an extension that browsers and Thunderbird read (WHATWG Encoding), and code page 950 does not have.
                    mail["body"] = {"k": "text", "sub": "plain", "text": ["こんにちは世界"], "cs": "big5", "cte": "base64"}
                elif what < 0.65:
                    mail["extra"] = [["X-Mozilla-Draft-Info", "internal/draft; vcard=0; receipt=0; DSN=0; uuencode=0"]]


def damaged(m, case):
    targets = []
    for account in case["accounts"]:
        for folder in account["folders"]:
            import tbprofile
            name = tbprofile.file_name(folder["path"][-1])
            if folder["mails"] and folder.get("store") != "maildir":
                targets.append(name)
            targets.append(name + ".msf")
    targets += ["prefs.js"] + (["local.sqlite"] if case.get("calendars") else []) + [b["file"] for b in case.get("books", [])] + (["virtualFolders.dat"] if case.get("searches") else [])
    case["damage"] = [{"file": m.pick(targets), "op": m.pick(["flip", "flip", "noise", "zero", "cut", "remove", "repeat"]), "at": round(m.r.random(), 6), "size": m.pick([1, 4, 40, 600]),
                       "seed": m.r.randrange(1 << 30)} for _ in range(m.r.randint(1, 3))]


def make(seed, family=None):
    if family is None:
        family = random.Random(f"family/{VERSION}/{seed}").choices(list(FAMILIES), list(FAMILIES.values()))[0]
    m = Maker(seed, family)
    m.tags = m.r.sample(TAGS, m.r.randint(0, 5))
    case = {"generator": VERSION, "seed": seed, "family": family, "options": {}, "tags": m.tags}
    if family in ("mail", "mime", "odd"):
        case["accounts"] = m.accounts(m.r.randint(1, 5), 7 if family == "mail" else 4)
    elif family == "pim":
        case["accounts"] = [{"id": "account1", "type": "none", "host": "Local Folders", "folders": [{"path": ["Inbox"], "mails": []}]}]
        m.pim(case, 6)
    elif family == "search":
        case["accounts"] = m.accounts(m.r.randint(1, 3), 4)
        m.search(case)
    else:
        case["accounts"] = m.accounts(m.r.randint(1, 3), 4)
        if m.chance(0.5):
            m.pim(case, 4)
        if m.chance(0.3):
            m.search(case)
    if family == "odd":
        odd(m, case)
    if family == "damage":
        damaged(m, case)
    if m.chance(0.12):
        case["options"]["dropExpunged"] = True
    if m.chance(0.12):
        case["options"]["junkHandling"] = "Folder"
    if family in ("mail", "mime") and m.chance(0.3):
        case["options"]["keepOriginals"] = False
        case["template"] = m.r.random() < 0.25          # given beside --profile, else in a config that names every folder
    case["second"] = family in ("mail", "mime", "search", "pim") and m.chance(0.35)
    return case
