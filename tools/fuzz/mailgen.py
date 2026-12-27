# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Writes one synthetic mail from a recipe, and states what must be found in the PST.

A recipe is plain JSON, so that the shrinker can take things out of it. The facts come from the recipe, never from
reading the mail back. Nothing here is taken from the converter.
"""

import base64
import hashlib
import random
import re
import time

FILETIME_ZERO = 116444736000000000
# Outlook 16 divides the name of a category at these. Each gets a character that looks the same and stays in one piece.
CATEGORY = str.maketrans({",": "\u201a", ";": "\u037e", "\u061b": "\u037e", "\ufe54": "\u037e", "\uff1b": "\u037e"})
DAYS = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"]
MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"]
NAMED_ZONES = {"GMT": 0, "UT": 0, "UTC": 0, "Z": 0, "EST": -300, "EDT": -240, "CST": -360, "CDT": -300, "MST": -420,
               "MDT": -360, "PST": -480, "PDT": -420}                         # RFC 5322 4.3
PICTURE = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC")


def filetime(seconds):
    return str(FILETIME_ZERO + int(seconds) * 10_000_000)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def file_bytes(spec):
    """The content of a file: {"text"}, {"png"} or {"seed", "size"}."""
    if "text" in spec:
        return spec["text"].encode("utf-8")
    if "png" in spec:
        return PICTURE + str(spec["png"]).encode()      # bytes after the end of a PNG make every picture another one
    return random.Random(spec["seed"]).randbytes(spec["size"])


# --- Headers --------------------------------------------------------------------------------------

def words(text, form, charset):
    """RFC 2047 words, each with whole characters and at most 75 letters."""
    out, chunk = [], ""

    def word(part):
        data = part.encode(codec(charset))
        if form == "b":
            return f"=?{charset}?B?{base64.b64encode(data).decode()}?="
        return f"=?{charset}?Q?" + "".join(chr(b) if chr(b).isalnum() and b < 128 else "_" if b == 32 else f"={b:02X}" for b in data) + "?="
    for letter in text:
        if chunk and len(word(chunk + letter)) > 75:
            out.append(word(chunk))
            chunk = ""
        chunk += letter
    return "\r\n ".join([*out, word(chunk)]) if text else ""


def header_text(text, form="auto", charset="utf-8"):
    if form == "auto":
        form = "raw" if text.isascii() and "=?" not in text and text == text.strip() and len(text) < 900 else "b"
    return text if form in ("raw", "8bit") else words(text, form, charset)


def address(person, form="auto"):
    name, mail = person
    if not name:
        return mail
    if name.isascii() and form in ("auto", "raw"):
        shown = name if re.fullmatch(r"[A-Za-z0-9 ]+", name) else '"' + name.replace("\\", "\\\\").replace('"', '\\"') + '"'
    else:
        shown = words(name, "q" if form == "q" else "b", "utf-8")
    return f"{shown} <{mail}>"


def people(persons, form="auto"):
    return ",\r\n ".join(address(p, form) for p in persons)


def date_text(date):
    """{"s": seconds since 1970, "z": minutes east, "f": form}. Every form has one meaning only."""
    zone, form = date.get("z", 0), date.get("f", "")
    local = time.gmtime(date["s"] + zone * 60)
    sign = "-" if zone < 0 else "+"
    where = f"{sign}{abs(zone) // 60:02}{abs(zone) % 60:02}"
    clock = f"{local.tm_hour:02}:{local.tm_min:02}:{local.tm_sec:02}"
    year = str(local.tm_year)
    day = f"{DAYS[local.tm_wday]}, "
    number = f"{local.tm_mday:02}"
    if form == "no-weekday":
        day = ""
    elif form == "one-digit":
        number = str(local.tm_mday)
    elif form == "comment":
        where += " (Some Place)"
    elif form == "two-digit-year":
        year = year[2:]
    elif form == "no-seconds":
        clock = clock[:5]
    elif form == "folded":
        day = f"{DAYS[local.tm_wday]},\r\n "
    elif form == "weekday-space":
        day = f"{DAYS[local.tm_wday]} ,  "
    elif form == "clock-spaces":                 # RFC 5322 4.3, obs-hour
        clock = clock.replace(":", " : ")
    elif form == "leap-second":
        clock = clock[:6] + "60"
    elif form.startswith("zone:"):
        where = form[5:]
    return f"{day}{number} {MONTHS[local.tm_mon - 1]} {year} {clock} {where}"


# --- Body -----------------------------------------------------------------------------------------

def flow(lines, delsp):
    """RFC 3676: each entry of `lines` is a paragraph."""
    out = []
    for line in lines:
        if line == "-- ":
            out.append(line)
            continue
        if line[:1] in (" ", ">") or line.startswith("From "):
            line = " " + line
        while len(line) > 70:
            cut = line.rfind(" ", 1, 68)
            if cut < 1:
                break
            # The space stays in the text, so with DelSp another one is added, which the reader removes.
            out.append(line[:cut + 1] + (" " if delsp else ""))
            line = line[cut + 1:]
            if line[:1] in (" ", ">") or line.startswith("From "):
                line = " " + line
        out.append(line)
    return "\r\n".join(out) + "\r\n"


def html_escape(text, form):
    text = text.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
    if form == "entities":
        return "".join(c if ord(c) < 128 else f"&#{ord(c)};" for c in text)
    if form == "hex":
        return "".join(c if ord(c) < 128 else f"&#x{ord(c):X};" for c in text)
    return text


def html_source(part):
    form = part.get("form", "plain")
    lines = [html_escape(line, form) for line in part["text"]]
    pictures = "".join(f'<p><img src="cid:{cid}" alt="picture"></p>\r\n' for cid in part.get("show", []))
    body = "".join(f"<p>{line}</p>\r\n" for line in lines) + pictures
    shape = part.get("shape", "bare")
    if shape == "bare":
        return body
    if shape == "table":
        return "<html><body><table>" + "".join(f"<tr><td>{line}</td></tr>\r\n" for line in lines) + f"</table>{pictures}</body></html>"
    if shape == "comment":
        return f"<!-- made by a test --><html><head><style>p {{ color: red }}</style></head><body>{body}<!-- end --></body></html>\r\n"
    meta = f'<meta http-equiv="Content-Type" content="text/html; charset={part.get("cs", "utf-8")}">'
    return f"<!DOCTYPE html>\r\n<html><head>{meta}<title>Not shown</title></head>\r\n<body bgcolor=\"#ffffff\">\r\n{body}</body></html>\r\n"


def text_of(part):
    if part["sub"] == "html":
        return html_source(part)
    if "flowed" in part:
        return flow(part["text"], part["flowed"])
    return "\r\n".join(part["text"]) + ("\r\n" if part.get("last", True) else "")


def codec(charset):
    """Python's Big5 has kana at other bytes than browsers and Thunderbird (WHATWG Encoding). The Hong Kong table has them at the same."""
    return "big5hkscs" if charset == "big5" else charset


def printable(line):
    """RFC 2045 6.7, one line. A space at the end is coded, because transport may remove it."""
    out, room = [b""], 75
    for i, byte in enumerate(line):
        plain = 33 <= byte <= 126 and byte != 61 or byte in (32, 9) and i + 1 < len(line)
        piece = bytes([byte]) if plain else b"=%02X" % byte
        if len(out[-1]) + len(piece) > room or (len(out[-1]) + len(piece) == room and piece in (b" ", b"\t")):
            out.append(b"")
        out[-1] += piece
    return b"=\r\n".join(out)


def encode(data, how):
    if how == "base64":
        coded = base64.b64encode(data).decode()
        return "\r\n".join(coded[i:i + 76] for i in range(0, len(coded), 76)).encode() + b"\r\n"
    if how == "quoted-printable":
        # Line breaks are those of the text. Everything else that is not plain ASCII is coded.
        return b"\r\n".join(printable(line) for line in data.split(b"\r\n"))
    return data


def transfer(data, wanted):
    """The wanted encoding, or one that can hold these bytes."""
    lines = data.split(b"\r\n")
    if wanted in ("7bit", "8bit") and (max(map(len, lines)) > 990 or re.search(rb"\r(?!\n)|(?<!\r)\n|\0", data)
                                       or (wanted == "7bit" and re.search(rb"[^\x00-\x7f]", data))):
        return "base64"
    if wanted == "quoted-printable" and re.search(rb"\r(?!\n)|(?<!\r)\n|\0", data):
        return "base64"
    return wanted


def parameter(name, value, form):
    """A file name in one of the ways that mail programs write it."""
    if form == "2047":                                    # not allowed, and very common
        return f'{name}="{words(value, "b", "utf-8")}"'.replace("\r\n ", " ")
    if form == "8bit":
        return name + '="' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'
    if form == "auto" and value.isascii():
        return name + '="' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'
    coded = "".join(chr(b) if b < 128 and (chr(b).isalnum() or chr(b) in "-._") else f"%{b:02X}" for b in value.encode("utf-8"))
    if form == "split" or len(coded) > 60:
        pieces = re.findall(r"(?:%..|[^%]){1,40}", coded)
        return ";\r\n ".join(f"{name}*{i}*={'utf-8' + chr(39) * 2 if i == 0 else ''}{piece}" for i, piece in enumerate(pieces))
    return f"{name}*=utf-8''{coded}"


class Writer:
    def __init__(self, token):
        self.token, self.count = token, 0

    def boundary(self, form):
        self.count += 1
        return {"odd": f"=_'({self.count})+,-./:=?{self.token}", "short": f"b{self.count}"}.get(form, f"----=_Part_{self.count}_{self.token}")

    def part(self, part):
        """(header lines, body bytes)"""
        kind = part["k"]
        if kind == "text":
            charset = part.get("cs", "utf-8")
            data = text_of(part).encode(codec(charset))
            how = transfer(data, part.get("cte", "8bit"))
            extra = f"; format=flowed{'; delsp=yes' if part['flowed'] else ''}" if "flowed" in part else ""
            named = f"; charset={charset}" if charset != "us-ascii" or not part.get("bare") else ""
            lines = [f"Content-Type: text/{part['sub']}{named}{extra}", f"Content-Transfer-Encoding: {how}"]
            return ([] if part.get("bare") and charset == "us-ascii" and how == "7bit" else lines), encode(data, how)
        if kind == "file":
            data = file_bytes(part["data"])
            how = transfer(data, part.get("cte", "base64"))
            form, name = part.get("nameform", "auto"), part.get("name")
            type_name = f"; {parameter('name', name, form)}" if name and part.get("typename", True) else ""
            lines = [f"Content-Type: {part.get('type', 'application/octet-stream')}{type_name}", f"Content-Transfer-Encoding: {how}"]
            if part.get("disp", "attachment"):
                lines.append(f"Content-Disposition: {part.get('disp', 'attachment')}" + (f";\r\n {parameter('filename', name, form)}" if name else ""))
            if part.get("cid"):
                lines.append(f"Content-ID: <{part['cid']}>")
            return lines, encode(data, how)
        if kind == "mail":
            inner = Writer(self.token + "i").mail(part["mail"])
            return ["Content-Type: message/rfc822", *(["Content-Disposition: attachment"] if part.get("marked", True) else [])], inner
        mark = self.boundary(part.get("boundary"))
        out = [part["pre"].encode() + b"\r\n"] if part.get("pre") else []
        for child in part["parts"]:
            lines, body = self.part(child)
            out.append(f"--{mark}\r\n".encode() + "".join(line + "\r\n" for line in lines).encode("utf-8") + b"\r\n" + body
                       + (b"" if "Content-Transfer-Encoding: base64" in lines and body else b"\r\n"))
        if not part.get("open"):
            out.append(f"--{mark}--\r\n".encode())
        kind = ' type="text/html";' if part["sub"] == "related" else ""
        return [f'Content-Type: multipart/{part["sub"]};{kind}\r\n boundary="{mark}"'], b"".join(out)

    def mail(self, r):
        h = []

        def add(name, value):
            h.append(f"{name.lower() if r.get('lower') else name}: {value}\r\n")
        state = r.get("state", {})
        if r.get("inline"):
            add("X-Mozilla-Status", f"{status_bits(state):04x}")
            add("X-Mozilla-Status2", "00000000")
            add("X-Mozilla-Keys", " ".join(state.get("tags", [])).ljust(80))
        for got in r.get("received", []):
            add("Received", f"from mail.example.com by mx.example.org with ESMTPS id {self.token};\r\n\t{date_text(got)}")
        add("From", people(r["from"], r.get("nameform", "auto")))
        if "sender" in r:
            add("Sender", address(r["sender"]))
        for name, key in (("Reply-To", "replyto"), ("To", "to"), ("Cc", "cc"), ("Bcc", "bcc")):
            if r.get(key):
                add(name, people(r[key], r.get("nameform", "auto")))
        if "subject" in r:
            add("Subject", header_text(r["subject"], r.get("subjectform", "auto"), r.get("subjectcs", "utf-8")))
        if "date" in r:
            add("Date", date_text(r["date"]))
        if r.get("msgid"):
            add("Message-ID", r["msgid"])
        if r.get("inreplyto"):
            add("In-Reply-To", r["inreplyto"])
        if r.get("refs"):
            add("References", "\r\n ".join(r["refs"]))
        for name, value in r.get("extra", []):
            add(name, value)
        add("MIME-Version", "1.0")
        lines, body = self.part(r["body"])
        for line in lines:
            h.append(line + "\r\n")
        return "".join(h).encode("utf-8") + b"\r\n" + body


def status_bits(state):
    return (state.get("read", 0) | state.get("replied", 0) << 1 | state.get("star", 0) << 2 | state.get("deleted", 0) << 3
            | state.get("forwarded", 0) << 12)


def render(recipe):
    data = Writer(re.sub(r"\W", "", recipe["id"])).mail(recipe)
    return data.replace(b"\r\n", b"\n") if recipe.get("lf") else data


# --- Facts ----------------------------------------------------------------------------------------

def body_facts(part, lf=False):
    """{"plain": text or None, "html": source or None, "shown": [lines], "files": [...]}. MIME says what is shown.

    "placed" is "shown" with the number of each picture that has no Content-ID and is not marked as an attachment. Thunderbird
    draws such a part where it stands, also when its bytes are no picture (mimeInlineImageClass in mimei.cpp and mimeiimg.cpp).
    """
    kind = part["k"]
    if kind == "text":
        if part["sub"] == "html":
            shown = [*part["text"], *(f"[cid:{cid}]" for cid in part.get("show", []))]
            return {"plain": None, "html": [html_source(part)], "shown": shown, "files": [], "texts": 1}
        # Outlook keeps the soft line breaks of flowed text. Only DelSp is taken out, because it adds spaces that nobody wrote.
        text = part["text"] if part.get("flowed", True) else flow(part["text"], False).split("\r\n")[:-1]
        return {"plain": "\n".join(text), "html": None, "shown": text, "files": [], "texts": 1}
    if kind == "file":
        data = file_bytes(part["data"])
        if lf and transfer(data, part.get("cte", "base64")) != "base64":
            data = data.replace(b"\r\n", b"\n")          # The mail itself has other line ends then.
        inline = part.get("disp") == "inline" and part.get("type", "").startswith("image/")
        return {"plain": None, "html": None, "shown": [], "texts": 0, "files": [
            {"name": part.get("name"), "size": len(data), "sha256": sha(data), "type": part.get("type", "application/octet-stream"), "cid": part.get("cid"),
             "inline": inline, "picture": "png" in part["data"]}], "placed": [0] if inline and not part.get("cid") else []}
    if kind == "mail":
        return {"plain": None, "html": None, "shown": [], "texts": 0, "files": [{"mail": facts({**part["mail"], "lf": lf}, attached=True)}]}
    children = [body_facts(child, lf) for child in part["parts"]]
    files, before = [], 0
    for child in children:
        child["placed"] = [line + before if isinstance(line, int) else line for line in child.get("placed", child["shown"])]
        files += child["files"]
        before = len(files)
    if part["sub"] == "alternative":
        plain = next((c["plain"] for c in children if c["plain"] is not None), None)
        rich = next((c for c in reversed(children) if c["html"]), None)
        chosen = rich or children[-1]
        return {"plain": plain, "html": rich and rich["html"], "shown": chosen["shown"], "files": files, "texts": chosen["texts"], "placed": chosen["placed"]}
    plains, htmls = [c["plain"] for c in children if c["plain"] is not None], [h for c in children for h in c["html"] or []]
    texts = sum(c["texts"] for c in children)
    return {"plain": plains[0] if len(plains) == 1 else None, "html": htmls or None, "shown": [line for c in children for line in c["shown"]],
            "files": files, "texts": texts, "placed": children[0]["placed"] if part["sub"] == "related" else [line for c in children for line in c["placed"]]}


def facts(r, attached=False):
    """What a reader of the PST must find for this mail."""
    draft = not attached and any(name.lower() == "x-mozilla-draft-info" for name, _ in r.get("extra", []))
    when = r.get("date")
    sent = None if when is None or draft else [filetime(when["s"])]
    if when and when.get("f") == "leap-second":
        start = when["s"] - when["s"] % 60
        sent = [filetime(start + 59), filetime(start + 60)]
    if when and when.get("f") == "no-seconds":
        sent = [filetime(when["s"] - when["s"] % 60)]
    if draft:
        sent = None                 # The date says when it was saved. It was never sent.
    got = [filetime(r["received"][0]["s"])] if r.get("received") else sent
    extra = {name.lower(): value for name, value in r.get("extra", [])}
    level = {"1": 2, "2": 2, "3": 1, "4": 0, "5": 0}.get(extra.get("x-priority", "")[:1], {"high": 2, "low": 0}.get(extra.get("importance"), 1))
    f = {"id": r["id"], "subject": r.get("subject", ""), "from": r["from"], "sender": r.get("sender", r["from"][0]), "replyto": r.get("replyto", []),
         "to": r.get("to", []), "cc": r.get("cc", []), "bcc": r.get("bcc", []), "sent": sent, "got": None if draft else got, "msgid": r.get("msgid"),
         "inreplyto": r.get("inreplyto"), "refs": r.get("refs", []), "importance": level, "draft": draft,
         "sensitivity": {"personal": 1, "private": 2, "company-confidential": 3}.get(extra.get("sensitivity", "").lower(), 0),
         "receipt": "disposition-notification-to" in extra}
    f.update(body_facts(r["body"], r.get("lf", False)))
    f["features"] = sorted(features(r))
    return f


def features(r):
    """Short names of what is unusual in this mail. They go into the fingerprint of a finding."""
    found = set()
    if r.get("date", {}).get("f"):
        found.add("date:" + r["date"]["f"])
    for key in ("subjectform", "nameform", "lower", "lf"):
        if r.get(key):
            found.add(f"{key}:{r[key]}")

    def walk(part):
        if part["k"] == "multi":
            found.add("multi:" + part["sub"])
            for child in part["parts"]:
                walk(child)
        elif part["k"] == "mail":
            found.add("attached-mail")
        elif part["k"] == "text":
            found.add(f"text:{part['sub']}")
            if part.get("cs") == "big5" and any(character.encode("cp950", "replace") != character.encode("big5hkscs", "replace") for character in text_of(part)):
                found.add("charset:big5-extended")
            if "flowed" in part:
                found.add("flowed:delsp" if part["flowed"] else "flowed")
                if part["flowed"] and "-- " in part["text"]:
                    found.add("flowed:delsp-signature")
        else:
            found.add("file")
    walk(r["body"])
    return found
