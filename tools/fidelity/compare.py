# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Judges converted mail against the original message, without any converter code.

compare_mbox() compares an exported message, compare_pst() a message from the independent PST dump.
Both return difference IDs; an empty list means nothing unexpected. An ID without a prefix is a
failure nobody has recorded. Prefixes:
  fixed:           a recorded failure now passes, so remove its entry
  changed:         a recorded failure now has another wrong value
  not-run:         a recorded failure names a check that did not run
  known:           a recorded failure, not accepted in release mode
  pending-native:  Outlook's own form is not proven yet, not accepted in release mode
  unverified:      a reader could not read the value, which is never a pass
  corpus:          the hand-written expectation contradicts the original message
"""

import base64
import email.utils
import hashlib
import html.parser
import json
import re
from dataclasses import dataclass, field

# Every difference that is ignored on purpose. Each has a test named test_rule_<name>.
RULES = {
    "header-name-case": "RFC 5322 header names are case-insensitive.",
    "header-folding": "A fold (line break plus one space or tab) is transport layout and reads as one space.",
    "encoded-words": "RFC 2047 words are compared as the characters they stand for.",
    "address-syntax": "Quotes and comments around a display name are syntax. Names, addresses, order and groups count.",
    "mime-boundary": "A boundary string only separates parts. Signed content is checked byte for byte instead.",
    "transfer-encoding": "Base64, quoted-printable and 8bit are compared as decoded bytes.",
    "text-charset": "Text is compared as characters, so the charset label may change with the encoding.",
    "text-line-endings": "CRLF and LF are the same line break in text. Never applied to other content.",
    "canonical-line-endings": "Signatures cover CRLF text, and mbox files may store LF.",
    "mbox-final-line-break": "Mbox cannot record whether a body without closing boundary ended in a line break.",
    "mbox-from-quoting": "Mbox writes '>From ' for a body line that starts with 'From '.",
    "implicit-mime-defaults": "No MIME headers means 7bit us-ascii text/plain (RFC 2045), so stating it adds nothing.",
    "subject-prefix-marker": "MS-PST stores two marker characters before a subject that has a prefix such as 'RE: '.",
    "recipient-name-defaults-to-address": "MS-OXCMAIL uses the address as display name when the source has none.",
    "recipient-type-grouping": "Order counts within To, Cc and Bcc. Outlook keeps no order between them.",
}

ABSENT = "absent"
EMPTY = "stored without data"
ADDRESS_HEADERS = {"from", "sender", "reply-to", "to", "cc", "bcc", "resent-from", "resent-sender", "resent-to",
                   "resent-cc", "resent-bcc", "disposition-notification-to", "return-receipt-to"}
# Compared as MIME parts or as state instead of as headers.
OTHER_HEADERS = {"mime-version", "content-type", "content-transfer-encoding", "content-disposition",
                 "x-mozilla-status", "x-mozilla-status2", "x-mozilla-keys"}
STATE_BITS = {"read": 0x0001, "replied": 0x0002, "starred": 0x0004, "expunged": 0x0008, "forwarded": 0x1000}
CODE_PAGES = {65001: "utf-8", 20127: "ascii", 28591: "iso-8859-1", 28605: "iso-8859-15", 50220: "iso-2022-jp"}


# --- Checks and verdict ---------------------------------------------------------------------------

@dataclass
class Check:
    id: str
    status: str  # pass, fail, unverified, pending, corpus
    expected: object = None
    actual: object = None


@dataclass
class Verdict:
    errors: list = field(default_factory=list)
    known: list = field(default_factory=list)
    pending: list = field(default_factory=list)
    passed: int = 0


def value_hash(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, ensure_ascii=False).encode("utf-8")).hexdigest()


def filetime(seconds):
    return int(seconds * 10_000_000) + 116_444_736_000_000_000


def _in_run(value, window):
    """Whether a FILETIME or a one-item Date header lies inside the run, given as two FILETIMEs."""
    try:
        if isinstance(value, list):
            value = filetime(email.utils.parsedate_to_datetime(*value).timestamp())
        return window is not None and window[0] <= int(value) <= window[1]
    except (TypeError, ValueError):
        return False


def _same(recorded, value, window=None):
    if recorded == {"runTime": True}:  # The converter wrote "now", so no exact value can be recorded.
        return _in_run(value, window)
    if isinstance(recorded, dict) and set(recorded) == {"valueSha256"}:
        return recorded["valueSha256"] == value_hash(value)
    return recorded == value


def judge(checks, known_failures, mode="development", window=None):
    """window: start and end of the run as FILETIMEs, for known failures recorded as {"runTime": true}."""
    if mode not in ("development", "release"):
        raise ValueError(f"unknown mode {mode}")
    verdict, recorded, seen = Verdict(), {k["check"]: k for k in known_failures}, set()
    for check in checks:
        seen.add(check.id)
        entry = recorded.get(check.id)
        if check.status in ("unverified", "corpus"):
            verdict.errors.append(f"{check.status}:{check.id}")
        elif check.status == "pending":
            verdict.pending.append(check.id)
            if mode == "release":
                verdict.errors.append("pending-native:" + check.id)
            if entry:
                verdict.errors.append("not-run:" + check.id)
        elif check.status == "pass":
            verdict.passed += 1
            if entry:
                verdict.errors.append("fixed:" + check.id)
        elif entry is None:
            verdict.errors.append(check.id)
        elif not (_same(entry["expected"], check.expected) and _same(entry["actual"], check.actual, window)):
            verdict.errors.append("changed:" + check.id)
        else:
            verdict.known.append(check.id)
            if mode == "release":
                verdict.errors.append("known:" + check.id)
    verdict.errors += ["not-run:" + name for name in recorded if name not in seen]
    return verdict


def _verdict_ids(checks, expected, prefix, mode):
    known = [k for k in expected.get("knownFailures", []) if k["check"].startswith(prefix + ".")]
    return judge(checks, known, mode).errors


def compare_mbox(original, result, expected, mode="development"):
    """original: the message as bytes, or None for a source that is not an mbox. result: None when missing."""
    return _verdict_ids(check_mbox(original, result, expected), expected, "mbox", mode)


def compare_pst(dump, expected, mode="development"):
    """dump: one entry of the validator's "messages", or None when the message is missing."""
    return _verdict_ids(check_pst(dump, expected), expected, "pst", mode)


_KEYS = {
    "": {"description", "class", "pst", "visible", "recoverable", "recipients", "attachments", "mbox", "outcome",
         "knownFailures", "match", "native"},
    "mbox": {"headers", "structure", "parts", "protected", "state"},
    "part": {"type", "text", "sha256", "name", "disposition", "damaged", "message"},
    "attachment": {"name", "visible", "sha256", "message", "mimeType"},
    "known": {"check", "expected", "actual", "finding", "stage"},
    "protected": {"part", "sha256"},
}


def validate(expected):
    """A misspelt key would silently check nothing, so refuse it."""
    def keys(kind, value):
        unknown = set(value) - _KEYS[kind]
        if unknown:
            raise ValueError(f"unknown key in expectation: {', '.join(sorted(unknown))}")

    def mbox(value):
        keys("mbox", value)
        for part in value.get("parts", []):
            keys("part", part)
            mbox(part.get("message", {}))
        for item in value.get("protected", []):
            keys("protected", item)
        if set(value.get("state", {})) - set(STATE_BITS) - {"keywords", "status2"}:
            raise ValueError("unknown state in expectation")

    keys("", expected)
    if '"runTime"' in json.dumps([{k: v for k, v in expected.items() if k != "knownFailures"},
                                  [entry.get("expected") for entry in expected.get("knownFailures", [])]]):
        raise ValueError("runTime describes a known failure, never an expectation")
    mbox(expected.get("mbox", {}))
    for attachment in _pending(expected.get("attachments", []))[0]:
        keys("attachment", attachment)
        validate(attachment.get("message", {}))
    names = [entry.get("check") for entry in expected.get("knownFailures", [])]
    if len(names) != len(set(names)):
        raise ValueError("the same check is recorded twice in knownFailures")
    for entry in expected.get("knownFailures", []):
        if set(entry) != _KEYS["known"]:
            raise ValueError("a known failure needs exactly: " + ", ".join(sorted(_KEYS["known"])))


# --- Reading mail ---------------------------------------------------------------------------------

def split_mbox(data):
    """The messages of an mbox file, without separator lines and quoting. Rule: mbox-from-quoting."""
    messages, current = [], None
    for line in re.findall(rb"[^\n]*\n|[^\n]+", data):
        if line.startswith(b"From "):
            current = []
            messages.append(current)
        elif current is None:
            raise ValueError("the mbox does not start with a separator line")
        else:
            current.append(line[1:] if re.match(rb">+From ", line) else line)
    # The last blank line belongs to the mbox format, not to the message.
    return [b"".join(lines[:-1] if len(lines) > 1 and lines[-1] in (b"\n", b"\r\n") else lines)
            for lines in messages]


def join_mbox(messages):
    """An mbox like Thunderbird's local folders."""
    out = []
    for message in messages:
        if not message.endswith(b"\n"):
            message += b"\r\n"
        out += [b"From - Mon Jan 01 00:00:00 2024\r\n", re.sub(rb"(?m)^(>*From )", rb">\1", message), b"\r\n"]
    return b"".join(out)


class Entity:
    """One MIME entity, read only as far as the comparison needs. Keeps the raw bytes for signatures."""

    def __init__(self, raw):
        self.raw, self.headers, self.children, self.outside = raw, [], [], []
        position, value = 0, None
        for match in re.finditer(rb"[^\n]*\n|[^\n]+", raw):
            line = match.group()
            text = line.rstrip(b"\r\n")
            if not text:
                position = match.end()
                break
            if text[:1] in b" \t" and value is not None:
                value.append(text)
            elif re.match(rb"[!-9;-~]+[ \t]*:", text):
                name, _, rest = text.partition(b":")
                value = [rest]
                self.headers.append((name.decode("ascii").strip(), value))
            else:
                break
            position = match.end()
        self.body = raw[position:]
        self.headers = [(name, unfold(lines)) for name, lines in self.headers]
        self.type, self.parameters = _parameters(self.header("content-type") or "text/plain")
        if "/" not in self.type:
            self.type = "text/plain"
        self.disposition, self.disposition_parameters = _parameters(self.header("content-disposition") or "")
        self.name = decode_words(self.disposition_parameters.pop("filename", "")
                                 or self.parameters.get("name", "")) or None
        self.boundary = self.parameters.pop("boundary", None)
        self.parameters.pop("name", None)
        self.charset = self.parameters.pop("charset", "us-ascii").lower()
        self.message = None
        if self.type.startswith("multipart/") and self.boundary:
            self._split()
        elif self.type in ("message/rfc822", "message/global"):
            self.message = Entity(self.decoded()[0])

    def header(self, name):
        return next((value for key, value in self.headers if key.lower() == name), None)

    def _split(self):
        mark = b"--" + re.escape(self.boundary.encode("utf-8", "surrogateescape"))
        lines = list(re.finditer(rb"(?m)^" + mark + rb"(--)?[ \t]*\r?(?:\n|\Z)", self.body))
        end = next((i for i, line in enumerate(lines) if line.group(1)), len(lines))
        for i, line in enumerate(lines[:end]):
            stop = lines[i + 1].start() if i + 1 < len(lines) else len(self.body)
            # The line break before a boundary belongs to the boundary. Without a closing boundary
            # the last one may be the mbox format's own. Rule: mbox-final-line-break.
            self.children.append(Entity(re.sub(rb"\r?\n\Z", b"", self.body[line.end():stop])))
        if lines:
            after = self.body[lines[end].end():] if end < len(lines) else b""
            self.outside = [t for t in (_loose_text(self.body[:lines[0].start()]), _loose_text(after)) if t]

    def decoded(self):
        """(bytes, error). Rule: transfer-encoding."""
        encoding = (self.header("content-transfer-encoding") or "7bit").strip().lower()
        if encoding == "base64":
            clean = re.sub(rb"\s", b"", self.body)
            try:
                return base64.b64decode(clean, validate=True), None
            except ValueError:
                # RFC 2045: ignore characters outside the alphabet, then keep every complete byte.
                usable = re.sub(rb"[^A-Za-z0-9+/]", b"", clean)
                usable = usable[:-1] if len(usable) % 4 == 1 else usable
                return base64.b64decode(usable + b"=" * (-len(usable) % 4)), "invalid base64"
        if encoding == "quoted-printable":
            joined = re.sub(rb"[ \t]*(\r?\n)", rb"\1", self.body)
            joined = re.sub(rb"=\r?\n", b"", joined)
            error = "invalid quoted-printable" if re.search(rb"=(?![0-9A-Fa-f]{2})", joined) else None
            return re.sub(rb"=([0-9A-Fa-f]{2})", lambda m: bytes([int(m[1], 16)]), joined), error
        if encoding in ("7bit", "8bit", "binary"):
            return self.body, None
        return self.body, "unknown transfer encoding"

    def is_text(self):
        return self.type.startswith("text/") or (self.type.startswith("message/") and self.message is None)

    def content(self):
        """(value, error): text for text parts, SHA-256 for the rest. Rules: text-charset, text-line-endings."""
        data, error = self.decoded()
        if not self.is_text():
            return hashlib.sha256(data).hexdigest(), error
        charset = "utf-8" if self.type.startswith("message/") else self.charset
        try:
            text = data.decode(charset)
        except (UnicodeDecodeError, LookupError):
            text, error = data.decode("latin-1"), "undecodable text"
        return text.replace("\r\n", "\n"), error

    def leaves(self):
        return [leaf for child in self.children for leaf in child.leaves()] if self.children else [self]

    def containers(self):
        return ([self] if self.children else []) + [c for child in self.children for c in child.containers()]

    def structure(self):
        if not self.children:
            return self.type
        return f"{self.type}({', '.join(child.structure() for child in self.children)})"

    def find(self, path):
        """The entity at an IMAP-style path such as "1.2", or None."""
        entity = self
        for number in path.split("."):
            entity = entity.message or entity
            if not 0 < int(number) <= len(entity.children):
                return None
            entity = entity.children[int(number) - 1]
        return entity


def _loose_text(data):
    return data.decode("utf-8", "replace").replace("\r\n", "\n").strip()


def unfold(lines):
    """Rule: header-folding. Only the one space after the colon is syntax; other whitespace counts."""
    text = lines[0] + b"".join(b" " + line[1:] for line in lines[1:])
    text = text[1:] if text[:1] in (b" ", b"\t") else text
    return text.decode("utf-8", "surrogateescape")


_WORD = r"=\?([^?\s]+)\?([BbQq])\?([^?\s]*)\?="


def decode_words(text):
    """Rule: encoded-words. Adjacent words are joined as bytes first: senders split characters between them."""
    def run(match):
        pieces = []
        for charset, kind, data in re.findall(_WORD, match.group()):
            charset = charset.split("*")[0].lower()
            try:
                raw = (base64.b64decode(data + "=" * (-len(data) % 4)) if kind in "Bb" else re.sub(
                    rb"=([0-9A-Fa-f]{2})", lambda m: bytes([int(m[1], 16)]), data.replace("_", " ").encode("ascii")))
            except ValueError:
                return match.group()
            if pieces and pieces[-1][0] == charset:
                pieces[-1][1] += raw
            else:
                pieces.append([charset, raw])
        try:
            return "".join(raw.decode(charset) for charset, raw in pieces)
        except (UnicodeDecodeError, LookupError):
            return match.group()
    return re.sub(rf"{_WORD}(?:\s+{_WORD})*", run, text)


def _parameters(value):
    """("type/subtype", {name: value}) with RFC 2231 continuations and charsets decoded."""
    head, *_ = value.split(";", 1)
    found, pieces = {}, {}
    for name, quoted, bare in re.findall(r';\s*([^\s=;]+)\s*=\s*(?:"((?:\\.|[^"\\])*)"|([^;]*))', value):
        text = re.sub(r"\\(.)", r"\1", quoted) if quoted else bare.strip()
        base, *rest = name.lower().split("*")
        if rest:
            number = int(rest[0]) if rest[0].isdigit() else 0
            pieces.setdefault(base, []).append((number, name.endswith("*"), text))
        else:
            found.setdefault(base, text)
    for base, items in pieces.items():
        charset, data = "utf-8", b""
        for number, encoded, text in sorted(items):
            if encoded and number == 0 and text.count("'") >= 2:
                charset, _, text = text.split("'", 2)
            raw = text.encode("utf-8", "surrogateescape")
            data += re.sub(rb"%([0-9A-Fa-f]{2})", lambda m: bytes([int(m[1], 16)]), raw) if encoded else raw
        try:
            found[base] = data.decode(charset or "utf-8")
        except (UnicodeDecodeError, LookupError):
            found[base] = data.decode("latin-1")
    return head.strip().lower(), found


def _addresses(text):
    """Canonical address list. Rule: address-syntax. Unreadable lists stay as text and so must match exactly."""
    out, name, address, comment, saw = [], "", None, "", False
    tokens = re.findall(r'"(?:\\.|[^"\\])*"|\((?:\\.|[^()\\])*\)|<[^<>]*>|[,:;]|[^",:;<>()]+', text)
    if "".join(tokens) != text:
        return text

    def finish():
        nonlocal name, address, comment, saw
        plain = decode_words(name.strip())
        if address is None:
            address, plain = plain, comment
        if saw:
            out.append(f"{json.dumps(plain, ensure_ascii=False)} <{address}>")
        name, address, comment, saw = "", None, "", False

    for token in tokens:
        if token[0] == '"':
            name, saw = name + re.sub(r"\\(.)", r"\1", token[1:-1]), True
        elif token[0] == "(":
            comment = decode_words(token[1:-1])
        elif token[0] == "<":
            address, saw = token[1:-1].strip(), True
        elif token == ",":
            finish()
        elif token == ":":
            out.append(f"group {json.dumps(decode_words(name.strip()), ensure_ascii=False)}")
            name, saw = "", False
        elif token == ";":
            finish()
            out.append("end of group")
        else:
            name, saw = name + token, saw or bool(token.strip())
    finish()
    return ", ".join(out)


def _header_value(name, text):
    return _addresses(text) if name in ADDRESS_HEADERS else decode_words(text)


# --- Mbox -----------------------------------------------------------------------------------------

def _headers(entity):
    """{lower-case name: [values]} in file order. Rule: header-name-case."""
    found = {}
    for name, value in entity.headers:
        if name.lower() not in OTHER_HEADERS:
            found.setdefault(name.lower(), []).append(_header_value(name.lower(), value))
    return found


def _order(entity, names):
    return [name.lower() for name, _ in entity.headers if name.lower() in names]


def _state(entity):
    def number(name):
        try:
            return int((entity.header(name) or "0").strip(), 16)
        except ValueError:
            return -1
    status = number("x-mozilla-status")
    state = {name: bool(status & bit) for name, bit in STATE_BITS.items()}
    state["status2"] = number("x-mozilla-status2")
    state["keywords"] = (entity.header("x-mozilla-keys") or "").split()
    return state


def _part_facts(entity, part, top):
    """What is compared for one leaf. The value of each fact is (value, reader error)."""
    text, error = part.content()
    if top and part is entity and part.is_text():
        text = text[:-1] if text.endswith("\n") else text  # Rule: mbox-final-line-break
    extra = dict(part.parameters)
    extra.update({"disposition " + key: value for key, value in part.disposition_parameters.items()})
    facts = {"type": (part.type, None), "content": (text, error), "name": (part.name, None),
             "disposition": (part.disposition or None, None), "parameters": (extra, None)}
    if part is not entity:  # The headers of the message itself are compared as message headers.
        for name, values in _headers(part).items():
            if name.startswith("content-"):
                facts[f"header[{name}]"] = (values, None)
    return facts


def _protected(entity, path):
    """SHA-256 of the raw entity, or of the whole body for an empty path. Rule: canonical-line-endings."""
    found = entity.find(path) if path else entity
    if found is None:
        return ABSENT
    raw = re.sub(rb"\r?\n", b"\r\n", found.raw if path else found.body)
    if not path:
        raw = re.sub(rb"(\r\n)*\Z", b"\r\n", raw, count=1)  # Both DKIM body forms ignore blank lines at the end.
    return hashlib.sha256(raw).hexdigest()


def check_mbox(original, result, expected):
    validate(expected)
    if result is None:
        return [Check("mbox.message", "fail", "present", ABSENT)]
    source = None if original is None else Entity(original)
    return ([Check("mbox.message", "pass")]
            + _check_entity(source, Entity(result), expected.get("mbox", {}), "mbox", True))


def _check_entity(source, target, want, prefix, top):
    checks = []

    def compare(name, value, actual, error=None):
        status = "unverified" if error else "pass" if value == actual else "fail"
        checks.append(Check(f"{prefix}.{name}", status, value, error or actual))

    def corpus(name, value, actual):
        if value != actual:
            checks.append(Check(f"{prefix}.{name}", "corpus", value, actual))

    # Headers: everything in the original, plus what the expectation states. Extra ones are differences too.
    in_source, in_target = _headers(source) if source else {}, _headers(target)
    stated = {}
    for name, values in want.get("headers", {}).items():
        name = name.lower()
        stated[name] = ABSENT if values == ABSENT else [_header_value(name, value) for value in values]
        if source:
            corpus(f"header[{name}]", stated[name], in_source.get(name, ABSENT))
    for name in dict.fromkeys([*in_source, *stated, *(in_target if source else [])]):
        compare(f"header[{name}]", stated.get(name, in_source.get(name, ABSENT)), in_target.get(name, ABSENT))
    if source:
        shared = {n for n in in_source if len(in_source[n]) == len(in_target.get(n, []))}
        compare("header-order", _order(source, shared), _order(target, shared))

    # Structure and parts.
    structure = want.get("structure")
    if source:
        structure = structure or source.structure()
        corpus("structure", structure, source.structure())
    if structure:
        compare("structure", structure, target.structure())
    if source:
        def details(entity):
            return [[c.parameters, {k: v for k, v in _headers(c).items() if k.startswith("content-")}
                     if c is not entity else {}] for c in entity.containers()]
        compare("containers", details(source), details(target))
        compare("outside-parts", [t for c in source.containers() for t in c.outside],
                [t for c in target.containers() for t in c.outside])
    _check_parts(source, target, want, prefix, top, compare, corpus, checks, bool(structure))

    for item in want.get("protected", []):
        name = f"protected[{item['part']}]"
        if source:
            corpus(name, item["sha256"], _protected(source, item["part"]))
        compare(name, item["sha256"], _protected(target, item["part"]))

    state = want.get("state", {})
    if source:
        actual = _state(source)
        for name, value in state.items():
            corpus(f"state.{name}", value, actual[name])
        state = {**actual, **state}
    if top:
        actual = _state(target)
        for name, value in state.items():
            compare(f"state.{name}", value, actual[name])
    return checks


def _check_parts(source, target, want, prefix, top, compare, corpus, checks, structure_checked):
    stated = want.get("parts")
    originals = source.leaves() if source else None
    results = target.leaves()
    if stated is None and originals is None:
        return
    if stated is not None and originals is not None and len(stated) != len(originals):
        corpus("parts", len(stated), len(originals))
        return
    count = len(stated) if stated is not None else len(originals)
    for i in range(max(count, len(results))):
        name, entry = f"parts[{i}]", stated[i] if stated is not None and i < count else {}
        if i >= count:
            compare(f"{name}.content", ABSENT, results[i].content()[0])
            continue
        facts = _part_facts(source, originals[i], top) if source else {}
        wanted = {key: value for key, (value, _) in facts.items()}
        if facts and facts["content"][1] and not entry.get("damaged"):
            corpus(f"{name}.content", "a readable part", facts["content"][1])
        for key in ("type", "name", "disposition"):
            if key in entry:
                if source:
                    corpus(f"{name}.{key}", entry[key], wanted[key])
                wanted[key] = entry[key]
        hashed = "sha256" in entry
        if "text" in entry or hashed:
            value = entry["sha256"] if hashed else entry["text"]
            if source:
                source_value = wanted["content"]
                if hashed and originals[i].is_text():
                    source_value = hashlib.sha256(source_value.encode("utf-8")).hexdigest()
                corpus(f"{name}.content", value, source_value)
            wanted["content"] = value
        if i >= len(results):
            compare(f"{name}.content", wanted.get("content", "present"), ABSENT)
            continue
        found = _part_facts(target, results[i], top)
        if structure_checked:
            wanted.pop("type", None)
        message = originals[i].message if source else None
        embedded = message is not None or "message" in entry
        if embedded:
            wanted.pop("content", None)  # Compared inside instead: its own boundaries may change.
        added = [k for k in found if source and k.startswith("header[") and k not in wanted]
        for key in [*wanted, *added]:
            value, (actual, error) = wanted.get(key, ABSENT), found.get(key, (ABSENT, None))
            if key == "content" and hashed and results[i].is_text():
                actual = hashlib.sha256(actual.encode("utf-8")).hexdigest()
            # A damaged original may stay damaged, but what can be read from it must be the same.
            compare(f"{name}.{key}", value, actual, None if entry.get("damaged") else error)
        if embedded:
            if results[i].message is None:
                compare(f"{name}.message", "message", results[i].type)
            else:
                checks += _check_entity(message, results[i].message, entry.get("message", {}),
                                        f"{prefix}.{name}.message", False)


# --- PST ------------------------------------------------------------------------------------------

def _pending(value):
    """(value, pending) for an expectation that may be {"value": ..., "pendingNative": true}."""
    if isinstance(value, dict) and "pendingNative" in value:
        return value["value"], bool(value["pendingNative"])
    return value, False


def _error(value):
    return value["error"] if isinstance(value, dict) and "error" in value else None


def _property_key(key):
    guid, colon, name = key.partition(":")
    return guid.strip("{}").upper() + colon + name if colon else key.upper()


class _ShownText(html.parser.HTMLParser):
    """The text of an HTML body in reading order. An image is shown as [its source]."""
    HIDDEN = {"head", "style", "script", "title", "template"}

    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.out, self.hidden = [], []

    def handle_starttag(self, tag, attributes):
        if tag in self.HIDDEN:
            self.hidden.append(tag)
        elif tag == "body":
            self.hidden.clear()
        elif tag == "img" and not self.hidden:
            self.out.append(f"[{dict(attributes).get('src')}]")
        elif tag in ("br", "p", "div", "tr", "td", "li"):
            self.out.append(" ")

    def handle_endtag(self, tag):
        if tag in self.hidden:
            del self.hidden[self.hidden.index(tag):]

    def handle_data(self, data):
        if not self.hidden:
            self.out.append(data)


def _html(props):
    """(text or None, error) for the HTML body as a user sees it."""
    if "0X1013" not in props:
        return None, None
    value = props["0X1013"]
    if value is None:
        return "", None
    if _error(value) or "base64" not in value:
        return None, _error(value) or "the dump has no HTML bytes"
    try:
        code_page = int(props.get("0X3FDE") or 0)
        text = base64.b64decode(value["base64"]).decode(CODE_PAGES.get(code_page, f"cp{code_page}"))
    except (ValueError, LookupError, TypeError):
        return None, "the HTML body cannot be decoded with its code page"
    parser = _ShownText()
    parser.feed(text)
    parser.close()
    return " ".join("".join(parser.out).split()), None


def _shown(props, kind):
    """(text, error, is HTML). Outlook shows the HTML body when there is one, and the report text of a report."""
    if str(kind).startswith("REPORT."):
        return (props.get("0X1001") or "").replace("\r\n", "\n"), None, False
    text, error = _html(props)
    if text is not None or error:
        return text, error, True
    plain = props.get("0X1000")
    if plain is None and props.get("0X1009") is not None:
        return None, "only an RTF body, which this check cannot read", False
    if _error(plain):
        return None, _error(plain), False
    return (plain or "").replace("\r\n", "\n"), None, False


def searchable(message):
    """All text of a message, attachments and attached mail included."""
    props = {_property_key(k): v for k, v in message.get("props", {}).items()}
    found = [v for v in props.values() if isinstance(v, str)]
    found += [item for v in props.values() if isinstance(v, list) for item in v if isinstance(item, str)]
    if isinstance(props.get("0X007D"), str):
        found += [decode_words(value) for _, value in Entity(props["0X007D"].encode("utf-8")).headers]
    found.append(_html(props)[0] or "")
    for key in ("recipients", "attachments"):
        for item in message.get(key) if isinstance(message.get(key), list) else []:
            found += [v for v in item.values() if isinstance(v, str)]
            if key == "attachments":
                found += [v for v in item.get("props", {}).values() if isinstance(v, str)]
            if isinstance(item.get("message"), dict):
                found += searchable(item["message"])
    return found


def check_pst(message, expected, prefix="pst"):
    validate(expected)
    if message is None:
        return [Check(f"{prefix}.message", "fail", "present", ABSENT)]
    checks = [Check(f"{prefix}.message", "pass")] if prefix == "pst" else []
    problem = message.get("error")
    checks.append(Check(f"{prefix}.readable", "unverified" if problem else "pass", "readable", problem))

    def compare(name, value, actual, error=None, pending=False):
        status = "unverified" if error else "pending" if pending else "pass" if value == actual else "fail"
        checks.append(Check(f"{prefix}.{name}", status, value, error or actual))

    if "class" in expected:
        value, pending = _pending(expected["class"])
        compare("class", value, message.get("class", ABSENT), _error(message.get("class")), pending)

    props = {_property_key(k): v for k, v in message.get("props", {}).items()}
    for key, wanted in expected.get("pst", {}).items():
        value, pending = _pending(wanted)
        actual = props.get(_property_key(key), ABSENT)
        error = _error(actual)
        if actual is None:
            actual = {"size": 0, "sha256": hashlib.sha256(b"").hexdigest()} if isinstance(value, dict) else \
                "" if value == "" else EMPTY
        if not error and isinstance(value, dict) and "mask" in value:
            actual = {"mask": value["mask"], "value": actual & value["mask"]} if isinstance(actual, int) else ABSENT
        elif not error and isinstance(value, dict) and "sha256" in value and isinstance(actual, dict):
            actual = {name: actual.get(name) for name in value}
        elif key == "0x0037" and isinstance(actual, str):
            actual = re.sub(r"\A\x01.", "", actual, flags=re.S)  # Rule: subject-prefix-marker
        elif key == "0x1000" and isinstance(actual, str):
            actual, value = actual.replace("\r\n", "\n"), value.replace("\r\n", "\n")  # Rule: text-line-endings
        compare(key, value, actual, error, pending)

    if expected.get("visible"):
        text, error, is_html = _shown(props, message.get("class"))
        position = 0
        for i, wanted in enumerate(expected["visible"]):
            value, pending = _pending(wanted)
            if error:
                compare(f"visible[{i}]", value, None, error)
                continue
            needle = " ".join(value.split()) if is_html else value
            at = text.find(needle, position)
            compare(f"visible[{i}]", value, value if at >= 0 else text, None, pending)
            position = at + len(needle) if at >= 0 else position

    if "recipients" in expected:
        _check_recipients(message, expected["recipients"], compare)
    if "attachments" in expected:
        _check_attachments(message, expected["attachments"], compare, checks, prefix)

    if expected.get("recoverable"):
        haystack = searchable(message)
        for i, value in enumerate(expected["recoverable"]):
            file = value["orFile"] if isinstance(value, dict) else None
            value = value["text"] if isinstance(value, dict) else value
            found = any(value in text for text in haystack) or (file is not None and file in haystack)
            compare(f"recoverable[{i}]", value, value if found else ABSENT)
    for i, fact in enumerate(expected.get("native", [])):
        compare(f"native[{i}]", fact, "only a mail client can show this", None, True)
    return checks


def _check_recipients(message, wanted, compare):
    wanted, pending = _pending(wanted)
    actual = message.get("recipients", {"error": "the dump has no recipient list"})
    error = _error(actual) or next((e for r in actual for v in (r, *r.values()) if (e := _error(v))), None)
    if error:
        compare("recipients", wanted, None, error)
        return

    def canonical(people):
        # Rules: recipient-type-grouping, recipient-name-defaults-to-address.
        return [{"type": p["type"], "name": p["name"] or p["address"], "address": p["address"]}
                for p in sorted(people, key=lambda p: p["type"])]
    compare("recipients", canonical(wanted), canonical(actual), None, pending)


def _check_attachments(message, wanted, compare, checks, prefix):
    wanted, all_pending = _pending(wanted)
    actual = message.get("attachments", {"error": "the dump has no attachment list"})
    if _error(actual):
        compare("attachments", len(wanted), None, _error(actual))
        return
    for i in range(max(len(wanted), len(actual))):
        name = f"attachments[{i}]"
        entry = wanted[i] if i < len(wanted) else None
        found = actual[i] if i < len(actual) else None
        if found is None:
            compare(name, "present", ABSENT, None, all_pending)
            continue
        props = {_property_key(k): v for k, v in found.get("props", {}).items()}
        shown_name = next((props[k] for k in ("0X3707", "0X3704") if props.get(k) is not None), None)
        inner = found.get("message")
        if entry is None:
            compare(name, ABSENT, {"name": shown_name, "method": found.get("method"), "sha256": found.get("sha256")},
                    None, all_pending)
            continue
        if "name" in entry:
            value, pending = _pending(entry["name"])
            compare(f"{name}.name", value, shown_name, _error(shown_name), pending or all_pending)
        hidden = props.get("0X7FFE")
        value, pending = _pending(entry["visible"])
        compare(f"{name}.visible", value, not hidden, _error(hidden), pending or all_pending)
        if "mimeType" in entry:
            compare(f"{name}.type", entry["mimeType"], props.get("0X370E", ABSENT), _error(props.get("0X370E")),
                    all_pending)
        if "sha256" in entry:
            digest = found.get("sha256")
            missing = None if isinstance(digest, str) else "the dump has no attachment hash"
            compare(f"{name}.content", entry["sha256"], digest, _error(found) or _error(digest) or missing,
                    all_pending)
        if "message" in entry:
            if _error(found) or _error(inner):
                compare(f"{name}.message", "message", None, _error(found) or _error(inner))
            elif inner is None:
                compare(f"{name}.message", "message", {"method": found.get("method"), "sha256": found.get("sha256")},
                        None, all_pending)
            else:
                checks += check_pst(inner, entry["message"], f"{prefix}.{name}.message")
