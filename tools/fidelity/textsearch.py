# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Saved searches with text: is there an Outlook search exactly when every mail gives a certain answer?

Outlook and the versions of Thunderbird agree about ASCII and disagree about other letters (text_hits.json has what they
found). This is the rule of the converter written a second time, from the mail and from the values in the PST. pim.py
runs it on random mail and searches. For every Outlook search it also compares what the definition finds in the PST with
what the criteria find in the source, for each of the ways to read other letters in FOLDS.
"""

import base64
import quopri
import random
import re
import sys
import unicodedata

MEASURED = {"contains", "doesn't contain", "is", "isn't", "begins with"}
LONG = 200
CHARSETS = {"utf-8", "us-ascii", *(f"iso-8859-{n}" for n in (1, 2, 9, 15)), *(f"windows-125{n}" for n in range(9))}
WORD = r"=\?([^?\s]+)\?([bBqQ])\?([^?\s]*)\?="


# --- The rule -------------------------------------------------------------------------------------

def measured(field, how, text):
    return field in ("subject", "from") and how in MEASURED and 0 < len(text) <= LONG and text == text.strip(" ") and re.fullmatch(r"[ !#-\[\]-~]+", text) is not None


def lower(text):
    return re.sub("[A-Z]", lambda m: m[0].lower(), text)


def finds(how, text, value):
    """Literally, with no mark behind the text that could change its last letter."""
    text, value = lower(text), lower(value)
    if how == "is":
        return text == value
    places = [m.start() for m in re.finditer(f"(?={re.escape(text)})", value)] if how == "contains" else [0] * value.startswith(text)
    behind = [value[p + len(text):][:1] for p in places]
    return any(not c or " " <= c <= "~" or unicodedata.category(c) in ("Lu", "Ll", "Lo", "Nd") for c in behind)


def may_find(how, text, value):
    """Whether it could find the text if each character that is not plain ASCII stood for any others or for none."""
    parts = re.split("[^ -~]", lower(value))
    text = lower(text)
    if len(parts) == 1:
        return finds(how, text, value)
    if how == "contains":
        return True
    pattern = ".*".join(map(re.escape, parts))
    if how == "is":
        return re.fullmatch(pattern, text) is not None
    return text.startswith(parts[0]) or parts[0].startswith(text)


def unfold(raw):
    return re.sub(r"[ \t]*\r?\n[ \t]*", " ", raw.rstrip(" \t\r\n")).strip(" \t")


def readings(raw):
    """What a field of several lines can become: the space around the end of a line stays, or a tab becomes a space, or all of it or what is behind it does."""
    raw = raw.strip(" \t\r\n")
    return {unfold(raw), re.sub(r"[\r\n]+[ \t]*", " ", raw), re.sub(r"[\r\n]+", "", raw), re.sub(r"[\r\n]+", "", raw.replace("\n\t", "\n "))}


def decode(raw):
    return decode_text(unfold(raw))


def decode_text(text):
    """None when two programs could read it in different ways."""
    if "=?" in text:
        out, at, before = "", 0, False
        for m in re.finditer(WORD, text):
            gap, charset, form, content = text[at:m.start()], m[1].lower(), m[2].lower(), m[3]
            if charset not in CHARSETS or "=?" in gap or not (m.start() == 0 or text[m.start() - 1] in " \t\"(") or not (m.end() == len(text) or text[m.end()] in " \t\")<,"):
                return None
            if form == "b":
                if not content or not re.fullmatch(r"(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?", content):
                    return None
                data = base64.b64decode(content)
            else:
                if re.search("=(?![0-9A-Fa-f]{2})", content):
                    return None
                data = quopri.decodestring(content.replace("_", "=20").encode())
            if not (before and not gap.strip(" \t")):
                out += gap
            try:
                out += data.decode(charset)
            except UnicodeDecodeError:
                return None
            at, before = m.end(), True
        if "=?" in text[at:]:
            return None
        text = out + text[at:]
    return None if any(unicodedata.category(c) == "Cc" and c != "\t" or c == "\ufffd" for c in text) else text


def fields(raw):
    """[(name, value)] of the header."""
    head = re.split(rb"\r?\n\r?\n", raw, maxsplit=1)[0].decode("utf-8")
    return [(m[1].lower(), m[2]) for m in re.finditer(r"(?m)^([!-9;-~]+)[ \t]*:((?:[^\n]*)(?:\n[ \t][^\n]*)*)", head)]


def certain(field, how, text, raw, stored):
    """stored: what the PST has for this mail, {"subject", "name", "address"}."""
    how = {"doesn't contain": "contains", "isn't": "is"}.get(how, how)
    there = [v for n, v in fields(raw) if n == field]
    if len(there) > 1:
        return False
    if field == "subject":
        if any(n == "content-type" and re.search("encrypted|pkcs7-mime", v, re.I) for n, v in fields(raw)):
            return False
        shown = [decode_text(t) for t in readings(there[0])] if there else [""]
        if None in shown:
            return False
        subject = stored["subject"]
        values = [subject, *([subject[:LONG]] if len(subject) > LONG else [])]
        for rest in {*shown, *(s.strip(" \t") for s in shown)}:
            values.append(rest)
            while mark := re.match(r"\s*[^\s:]{1,5}\s*(\[\d+\]|\(\d+\))?\s*:\s*", rest):
                rest = rest[mark.end():]
                values.append("Re: " + rest)
        apart = re.match(r"[^\d: ]{1,3}: ", subject)
        if apart and how != "contains":
            values.append(subject[apart.end():])
        elif apart and finds(how, text, subject) and not any(finds(how, text, part) for part in (apart[0], subject[apart.end():])):
            return False
        return all(finds(how, text, v) for v in values) or not any(may_find(how, text, v) for v in values)
    name, address = stored["name"], stored["address"]
    if not there or not name or not address or len(name) > LONG or len(address) > LONG:
        return False
    whole = [decode_text(t) for t in readings(there[0])]
    if None in whole:
        return False
    return author(how, text, whole, name, address)


def author(how, text, whole, name, address):
    here = any(finds(how, text, v) for v in (name, address))
    if how == "contains":
        return all(finds(how, text, w) for w in whole) if here else not any(may_find(how, text, v) for v in (name, address, *whole))
    return here or not any(may_find(how, text, v) for v in (name, address))


def simple(text, name, address):
    """One author, in a form that every program takes apart in the same way."""
    text = re.sub(r"[ \t]+<", " <", text)
    quoted = re.fullmatch(r'"([^"\\]*)" ?<([^\s<>]+)>', text)
    plain = re.fullmatch(r'([^"\\,;:()<>@\[\]]*?) ?<([^\s<>"\\,;:()\[\]]+)>', text) or re.fullmatch(r'()([^\s<>"\\,;:()\[\]]+)', text)
    found = quoted or plain
    if not found or quoted and "=?" in quoted[1]:
        return False
    shown = quoted[1] if quoted else decode(plain[1])
    return shown is not None and found[2] == address and (shown or address) == name and "  " not in shown


def answer_is_certain(term, raw, stored):
    field, how, text = term
    if not certain(field, how, text, raw, stored):
        return False
    return field == "subject" or how == "contains" or all(simple(t, stored["name"], stored["address"]) for t in readings([v for n, v in fields(raw) if n == "from"][0]))


# --- What the programs find -----------------------------------------------------------------------

def without_marks(text):
    return "".join(c for c in unicodedata.normalize("NFKD", text) if not unicodedata.combining(c))


FOLDS = {"letters as they are": str.lower, "without accents": lambda t: without_marks(t).lower()}


def holds(how, text, values, fold):
    text, values = fold(text), [fold(v) for v in values]
    if how in ("doesn't contain", "isn't"):
        return not holds({"isn't": "is"}.get(how, "contains"), text, values, str)
    return any(text in v if how == "contains" else text == v if how == "is" else v.startswith(text) for v in values)


def thunderbird(term, raw, stored, star, fold):
    """The subject with "Re: " put back, and for "contains" the whole field of the author."""
    field, how, text = term
    if field == "status":
        return star == (how == "is")
    there = [v for n, v in fields(raw) if n == field]
    whole = (decode(there[0]) or unfold(there[0])) if there else ""
    if field == "subject":
        rest = re.sub(r"^(?:\s*re(?:\[\d+\]|\(\d+\))?:\s*)+", "", whole, flags=re.I)
        return holds(how, text, ["Re: " + rest if rest != whole else whole], fold)
    return holds(how, text, [whole] if how == "contains" else [stored["name"], stored["address"]], fold)


def outlook(tree, stored, star, fold):
    """[MS-OXCDATA] 2.12 for the restrictions that pim.restriction reads."""
    kind, *rest = tree
    if kind in ("and", "or"):
        return (all if kind == "and" else any)(outlook(t, stored, star, fold) for t in rest)
    if kind == "not":
        return not outlook(rest[0], stored, star, fold)
    if kind == "property":
        assert rest[1] == 0x10900003 and rest[0] == 4, tree
        return (2 if star else None) == rest[2][1]
    assert kind == "content" and rest[1] == rest[2][0], tree
    value = {0x0037001F: stored["subject"], 0x0042001F: stored["name"], 0x0065001F: stored["address"]}[rest[1]]
    return holds({0x10000: "is", 0x10001: "contains", 0x10002: "begins with"}[rest[0]], rest[2][1], [value], fold)


# --- Random mail and searches ---------------------------------------------------------------------

WORDS = ["invoice", "Invoice", "INVOICE", "invoices", "invoic", "in voice", "inv-oice", "bill", "anna", "Anna", "anne", "one", "re", "ab", "a", "report", "aage", "7", "(1)"]
SPECIAL = ["\u00f8", "B\u00f8ger", "invo\u0131ce", "invoice\u0301", "\uff49nvoice", "stra\u00dfe", "\u65e5\u672c", "\u017f", "\u200d", "\u00a0", "e\u0301", "\U0001f389", "\u00e5nna", "\u2019"]
SEARCHED = ["invoice", "invoice one", "in", "bill", "anna", "re:", "re: invoice", "one", "a", "report a", "aage", "anna@example.com", "example", "(1)", "zebra", "<anna", "x" * 40]


def encoded(rng, text):
    data = text.encode()
    if rng.random() < 0.5:
        return "=?utf-8?B?" + base64.b64encode(data).decode() + "?="
    return "=?UTF-8?q?" + "".join(chr(b) if chr(b).isalnum() and b < 128 else "_" if b == 32 else f"={b:02X}" for b in data) + "?="


def words(rng, odd):
    picked = [rng.choice(SPECIAL if rng.random() < odd else WORDS) for _ in range(rng.randint(1, 4))]
    return rng.choice([" "] * 9 + ["  "]).join(picked)


def field_text(rng, text, odd):
    """The text as a field says it: as it is, folded, in one or two encoded words, or in a damaged one."""
    if not text.isascii() or rng.random() < 0.15:
        cut = text.find(" ") if rng.random() < 0.5 else -1
        text = encoded(rng, text) if cut < 1 else encoded(rng, text[:cut]) + " " + encoded(rng, text[cut:])
        if rng.random() < odd / 3:
            text = rng.choice(["x" + text, text[:-3] + "=?=", text.replace("utf-8", "x-none"), "=?utf-8?q?=C3?= =?utf-8?q?=B8?= " + text])
    elif " " in text and rng.random() < 0.2:
        text = text.replace(" ", rng.choice(["\r\n ", "\r\n ", "\r\n  ", "\r\n\t", "\t"]), 1)
    return text


def mail(rng, number, odd):
    lines, star = [], rng.random() < 0.3
    name, address = words(rng, odd), rng.choice(["anna@example.com", "bob@example.org", "annabel@example.net", "invoice@example.com"])
    form = rng.random()
    text = field_text(rng, name, odd)
    author = f"{text} <{address}>" if form < 0.5 else address if form < 0.7 else f'"{name}" <{address}>' if name.isascii() else f"{encoded(rng, name)} <{address}>"
    if rng.random() < odd / 4:
        author = rng.choice([f"{address} (Anna)", f"Anna <{address}>, Bob <bob@example.org>", "Anna <>", f"Bill, Anna <{address}>", f'"An\\na" <{address}>', f"anna@example.com <{address}>"])
    if rng.random() > odd / 10:
        lines.append(f"From: {author}")
    if rng.random() < 0.1:
        lines.append("Sender: Anna Secretary <secretary@example.com>")
    subject = field_text(rng, words(rng, odd), odd)
    if rng.random() < 0.25:
        subject = rng.choice(["Re: ", "Re: ", "RE: ", "Fw: ", "Re: Re: ", "AW: ", "Re:", "Re[2]: ", "Note: "] if rng.random() < odd * 2 else ["Re: "]) + subject
    if rng.random() < odd / 5:
        subject = "bill " * 60 + subject
    if rng.random() > 0.05:
        lines.append("Subject: " + (subject if rng.random() > 0.05 else ""))
    if rng.random() < odd / 5:
        lines.append("Subject: invoice")
    if rng.random() < odd / 10:
        lines.append('Content-Type: multipart/encrypted; protocol="application/pgp-encrypted"; boundary=x')
    lines += ["To: Bob <bob@example.org>", "Date: Fri, 01 Mar 2024 10:00:00 +0100", f"Message-ID: <m{number}@example.com>"]
    raw = ("\r\n".join(lines) + "\r\n\r\n").encode() + (b"--x\r\nContent-Type: application/pgp-encrypted\r\n\r\nVersion: 1\r\n--x--\r\n" if any("pgp" in line for line in lines) else b"text\r\n")
    return {"id": f"m{number}@example.com", "raw": raw, "star": star}


def make(seed, folders=40, each=8, mails=9):
    rng = random.Random(seed)
    done, number, searches = [], 0, []
    for f in range(folders):
        odd = rng.choice([0, 0, 0, 0.05, 0.3])
        done.append([mail(rng, number + i, odd) for i in range(rng.randint(0, mails))])
        number += mails
    for n in range(folders * each):
        count = rng.choice([1, 1, 1, 2, 3])
        terms = []
        for _ in range(count):
            kind = rng.random()
            terms.append(("status", rng.choice(["is", "isn't"]), "flagged") if kind < 0.15 else (rng.choice(["body", "to"]), "contains", "a") if kind < 0.18 else
                         (rng.choice(["subject", "from"]), rng.choice([*sorted(MEASURED), *(["ends with"] if rng.random() < 0.1 else [])]), rng.choice([*SEARCHED, *(SPECIAL if rng.random() < 0.1 else [])])))
        word = "OR" if rng.random() < 0.5 else "AND"
        text = " ".join(f"{word} ({field},{how},{'%s%s%s' % (chr(34), value, chr(34)) if ')' in value else value})" for field, how, value in terms)
        searches.append({"name": f"s{n}", "any": word == "OR", "list": terms, "terms": text, "in": sorted(rng.sample(range(folders), rng.choice([1, 1, 2])))})
    return done, searches


def title(stored):
    """Without the two letters that say how long the "Re:" is (MS-PST 2.5.3.1.1.1)."""
    return stored[2:] if stored.startswith("\x01") else stored


def run(runner, work, seed=1):
    """[(search, what, why)] and how many searches were compared."""
    import pim
    import tbprofile
    folders, searches = make(seed)
    path = lambda n: ["Local Folders", f"F{n}"]
    tbprofile.write({"accounts": [{**pim.ACCOUNT, "folders": [{"path": path(n)[1:], "mails": [], "msf": False} for n in range(len(folders))]}],
                     "searches": [{"name": s["name"], "terms": s["terms"], "account": "account1", "scope": [["account1", path(n)[1:]] for n in s["in"]]} for s in searches]}, work / "profile")
    for n, mails in enumerate(folders):
        (work / "profile" / "Mail" / "Local Folders" / f"F{n}").write_bytes(b"".join(
            b"From - Fri Mar 01 10:00:00 2024\r\nX-Mozilla-Status: %s\r\nX-Mozilla-Status2: 00000000\r\n" % (b"0005" if m["star"] else b"0001") + m["raw"] + b"\r\n" for m in mails))
    result, _, psts = runner.convert(work / "convert", profile=work / "profile")
    if len(psts) != 1:
        return [("run", "convert", f"exit {result.code}: {result.stdout[-500:]} {result.stderr[-500:]}")], 0
    dump, _ = runner.dump(psts[0], work / "read")
    values = {m["props"]["0x1035"].strip("<>"): {"subject": title(m["props"].get("0x0037") or ""), "name": m["props"].get("0x0042") or "", "address": m["props"].get("0x0065") or ""} for m in dump["messages"]}
    wrong = [("run", "mail", f"{sum(map(len, folders))} in the source, {len(values)} in the PST")] if len(values) != sum(map(len, folders)) else []
    trees, native = {i["props"]["0x0037"]: i["props"]["0x6845"] for i in dump["searchItems"]}, 0
    for s in searches:
        mails = [m for n in s["in"] for m in folders[n]]
        wanted = all(t[0] == "status" or measured(*t) and all(answer_is_certain(t, m["raw"], values[m["id"]]) for m in mails) for t in s["list"])
        if wanted != (s["name"] in trees):
            unsure = [(t, m["raw"].decode().split("\r\n\r\n")[0], values[m["id"]]) for t in s["list"] for m in mails if measured(*t) and not answer_is_certain(t, m["raw"], values[m["id"]])][:1]
            wrong.append((s["name"], "native", f"{s['terms']}: {'missing' if wanted else 'not expected'} {unsure}"))
        if s["name"] not in trees:
            continue
        native += 1
        tree = pim.tree_of(trees[s["name"]])
        for reading, fold in FOLDS.items():
            there = [m["id"] for m in mails if (any if s["any"] else all)(thunderbird(t, m["raw"], values[m["id"]], m["star"], fold) for t in s["list"])]
            try:
                here = [m["id"] for m in mails if outlook(tree, values[m["id"]], m["star"], fold)]
            except (AssertionError, KeyError) as unknown:
                here = f"has a condition that was not measured: {unknown!r}"
            if there != here:
                wrong.append((s["name"], reading, f"{s['terms']}: Thunderbird {there}, Outlook {here}"))
    kept = sum(i["count"] for i in result.final["issues"] if i["code"] == "saved-search-kept")
    if kept != len(searches) - native:
        wrong.append(("run", "saved-search-kept", f"{kept}, but {len(searches) - native} searches are not in Outlook"))
    if min(native, kept) < len(searches) // 10:
        wrong.append(("run", "cases", f"{native} of {len(searches)} are in Outlook, so the run says little"))
    return wrong, len(searches)


if __name__ == "__main__":
    import tempfile
    from pathlib import Path
    sys.path[:0] = [str(Path(__file__).resolve().parent.parent / "fuzz")]
    import tools
    sys.stdout.reconfigure(encoding="utf-8")
    failed = 0
    for seed in range(int(sys.argv[3]), int(sys.argv[4])):
        with tempfile.TemporaryDirectory(prefix="text-", ignore_cleanup_errors=True) as temp:
            wrong, count = run(tools.Tools(sys.argv[1], sys.argv[2]), Path(temp), seed)
        failed += len(wrong)
        print(f"seed {seed}: {count} searches, {len(wrong)} wrong", *wrong[:5], sep="\n  ")
    sys.exit(failed > 0)
