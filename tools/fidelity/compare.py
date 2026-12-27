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
  changed-pending: a pending check no longer has the recorded value
  unrecorded-pending: a pending check has no recorded value in pendingActual
  unverified:      a reader could not read the value, which is never a pass
  corpus:          the hand-written expectation contradicts the original message
"""

import base64
import email.utils
import hashlib
import html.parser
import json
import ntpath
import re
import struct
from dataclasses import dataclass, field

# Every difference that is ignored on purpose. Each has a test named test_rule_<name>.
RULES = {
    "header-name-case": "RFC 5322 header names are case-insensitive.",
    "header-folding": "A fold (line break plus one space or tab) is transport layout and reads as one space.",
    "encoded-words": "RFC 2047 words are compared as the characters they stand for.",
    "address-syntax": "Quotes around a display name are syntax, and a comment is the name when there is no other. Names, "
                      "addresses, other comments, order and groups count.",
    "mime-boundary": "A boundary string only separates parts. Signed content is checked byte for byte instead.",
    "transfer-encoding": "Base64, quoted-printable and 8bit are compared as decoded bytes.",
    "text-charset": "Text is compared as characters, so the charset label may change with the encoding.",
    "text-line-endings": "CRLF and LF are the same line break in text. Never applied to other content.",
    "canonical-line-endings": "Signatures cover CRLF text, and mbox files may store LF.",
    "mbox-final-line-break": "Mbox cannot record whether a body without closing boundary ended in a line break. When Outlook dropped the "
                             "last one, the text of the original is right as well.",
    "mbox-from-quoting": "Mbox writes '>From ' for a body line that starts with 'From '.",
    "added-location": "A picture whose link in the HTML is spelled in another way than its Content-ID may get that link as its "
                      "Content-Location. A checksum of the ID, the link and the picture beside it proves that it was added.",
    "added-copy": "Outlook shows the first picture that fits a link, Thunderbird the last. The mail may end with a second copy of the "
                  "first one, with a checksum. It is not in the list of files.",
    "implicit-mime-defaults": "No MIME headers means 7bit us-ascii text/plain (RFC 2045), so stating it adds nothing.",
    "boundary-repair": "A result may close a multipart that the original left open. That adds only the closing line.",
    "container-transfer-encoding": "A multipart may only say 7bit, 8bit or binary, which follows from its parts.",
    "related-type": "RFC 2387 requires the type of the first part in a multipart/related, and Outlook keeps no parameters of a "
                    "group inside a mail. One that the original left out may be stated, when it is the right one.",
    "blank-lines-outside-parts": "Line breaks before the first and after the last boundary hold no text.",
    "repeated-file-name": "name and filename are the same fact when they are equal. A different name is compared.",
    "subject-prefix-marker": "MS-PST stores two characters before the subject. The prefix length in them is "
                             "its own check.",
    "empty-text-property": "A text of no characters is the same whether absent, stored empty or without data.",
    "class-case": "MS-OXCMSG compares message classes without regard to case.",
    "report-class": "Outlook's own import keeps a delivery report as IPM.Note with every part attached. A REPORT "
                    "class holds the text in 0x1001 and may hold a part marked inReport as properties, which "
                    "recoverable then checks.",
    "short-file-name": "0x3704 may hold the file name in 8.3 form, as Outlook writes it, or the full name.",
    "attached-mail-name": "Outlook names attached mail in 0x3001 and adds its size, such as ' (377 bytes)'.",
    "html-whitespace": "HTML shows a run of spaces, tabs and line breaks as one space. A no-break space, a <br>, a "
                       "new paragraph and text in <pre> count.",
    "shown-text-parts": "Line breaks between two text parts, and after the last text, hold no text. 0x1000 and 0x1013 "
                        "are compared with them.",
    "recipient-name-defaults-to-address": "MS-OXCMAIL uses the address as display name when the source has none.",
    "recipient-type-grouping": "Order counts within To, Cc and Bcc. Outlook keeps no order between them.",
}

ABSENT = "absent"
EMPTY = "stored without data"
ADDRESS_HEADERS = {"from", "sender", "reply-to", "to", "cc", "bcc", "resent-from", "resent-sender", "resent-to",
                   "resent-cc", "resent-bcc", "disposition-notification-to", "return-receipt-to"}
# Compared as MIME parts or as state instead of as headers.
OTHER_HEADERS = {"content-type", "content-transfer-encoding", "content-disposition",
                 "x-mozilla-status", "x-mozilla-status2", "x-mozilla-keys"}
STATE_BITS = {"read": 0x0001, "replied": 0x0002, "starred": 0x0004, "expunged": 0x0008, "forwarded": 0x1000}

# What every expectation must state about a message and an attachment, absence included.
KEYWORDS = "{00020329-0000-0000-C000-000000000046}:Keywords"
MADE_UP_NAME = "{00020329-0000-0000-C000-000000000046}:ContinuMailMadeUpName"  # Holds the name that is ours.
CORE_PROPERTIES = ["0x0017", "0x0036", "0x0037", "0x0039", "0x0042", "0x0065", "0x004F", "0x0050", "0x0070", "0x007D",
                   "0x0C1A", "0x0C1F", "0x0E06", "0x0E07", "0x1000", "0x1013", "0x1035", "0x1039", "0x1042",
                   "0x1081", "0x1082", "0x1090", "0x3FDE", KEYWORDS]
CORE_MASK = 0x003D  # Bits of 0x0E07 that must be stated: read, submitted, unsent, has attachments and from me.
CORE_ATTACHMENT = ["name", "mimeType", "contentId", "location", "flags", "hidden"]
ATTACHMENT_FIELDS = {"mimeType": "0x370E", "contentId": "0x3712", "location": "0x3713", "flags": "0x3714",
                     "hidden": "0x7FFE", "charset": "0x371B",  # charset is optional: only text files have one.
                     "created": "0x3007", "modified": "0x3008"}  # Optional: only when the mail has the date (RFC 2183).

# Properties that may differ from message to message without a check. Any other one must be stated in the
# expectation or have a fixed value in _derived, _derived_recipient or _derived_attachment, or it fails.
UNCHECKED_PROPERTIES = {
    "message": {
        "0x0071": "Conversation index: made from the time and a random number by the program that stores the message.",
        "0x6611":
            "Our note about the order of the parts. mbox.structure and mbox.parts show whether it works.",
        "{00020329-0000-0000-C000-000000000046}:ContinuMailAuthors":
            "Our proof that the stored From field with several authors is still right. mbox.header[from] shows whether it works.",
        "0x6612":
            "The title of the calendar text when it is not the subject, for the way back.",
        "{00020329-0000-0000-C000-000000000046}:ContinuMailMeeting":
            "Our proof that the stored calendar text is still that of the meeting. mbox.parts shows whether it works.",
        "0x0E08": "Size of the message in this PST.",
        "0x3007": "When this PST item was created.",
        "0x3008": "When this PST item was changed.",
        "0x300B": "Random search key of this PST item.",
        "0x6604": "Size of the attachments in this PST. Their content is compared.",
    },
    "hidden": {
        "0x001A": "The class, which is compared.",
        "0x0037": "Outlook repeats the class here.",
        "0x0039": "When this item was made.",
        "0x0071": "Conversation index.",
        "0x0E06": "When this item was made.",
        "0x0E07": "The flag that makes the item hidden.",
        "0x0E08": "Size of the item in this PST.",
        "0x0E17": "Status, unused.",
        "0x0E1D": "Outlook repeats the class here.",
        "0x3007": "When this item was made.",
        "0x3008": "When this item was made.",
        "0x300B": "Random search key of this item.",
        "0x7C08": "The settings themselves, with a new GUID and time in every run. run.HIDDEN_ITEMS states their size.",
    },
    "recipient": {
        "0x300B": "Search key made from the address, which is compared.",
        "0x67F2": "Row number in this PST.",
        "0x67F3": "Row version in this PST.",
    },
    "attachment": {
        "0x0E20": "Size of the attachment in this PST. The content is compared.",
        "0x3701": "The content, which is compared by its hash or as a message.",
        "0x370B": "Position in an RTF body. This check cannot read those.",
    },
}
# Every value from _derived, _derived_recipient and _derived_attachment must be stored, except these. When one of them
# is stored it is compared all the same.
SIDE_EFFECTS = "{00062008-0000-0000-C000-000000000046}:0x8510"
MAY_BE_ABSENT = {
    "message": {
        "0x0026": "Priority. Outlook leaves it out for normal mail. A case with another priority states it.",
        "0x0E17": "Message status, always 0 in a file.",
        "0x1016": "Which body came first. Outlook leaves it out and looks at the bodies that are there.",
        "0x1080": "Icon. Leaving it out means -1, the ordinary one. A case with another icon states it.",
        SIDE_EFFECTS: "Which windows Outlook opens for actions on this item. Outlook leaves it out for ordinary mail.",
    },
    "recipient": {
        "0x0FFE": "Object type, always 6 for a recipient.",
        "0x3900": "Display type, 0 for an ordinary mailbox.",
        "0x5FF6": "Copy of the name in 0x3001.",
        "0x5FF7": "Copy of the entry in 0x0FFF.",
        "0x5FFD": "Leaving it out means an ordinary recipient, not an organiser.",
        "0x5FFF": "Leaving it out means no answer to a meeting request.",
    },
    "attached mail": {
        "0x3703": "An attached mail has a subject and no file name.",
    },
}
CODE_PAGES = {65001: "utf-8", 20127: "ascii", 28591: "iso-8859-1", 28605: "iso-8859-15", 50220: "iso-2022-jp"}


# --- Checks and verdict ---------------------------------------------------------------------------

@dataclass
class Check:
    id: str
    status: str  # pass, fail, unverified, pending, native, corpus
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


def judge(checks, known_failures, mode="development", window=None, pending_actual=None):
    """window: start and end of the run as FILETIMEs, for values recorded as {"runTime": true}.
    pending_actual: {check ID: value the converter gives today}. A pending check is not accepted with another one."""
    if mode not in ("development", "release"):
        raise ValueError(f"unknown mode {mode}")
    verdict, recorded, seen = Verdict(), {k["check"]: k for k in known_failures}, set()
    pending_actual = pending_actual or {}
    for check in checks:
        seen.add(check.id)
        entry = recorded.get(check.id)
        if check.status in ("unverified", "corpus"):
            verdict.errors.append(f"{check.status}:{check.id}")
        elif check.status in ("pending", "native"):  # native: no dump can show it, so there is no value to record
            verdict.pending.append(check.id)
            if check.status == "pending":
                if check.id not in pending_actual:
                    verdict.errors.append("unrecorded-pending:" + check.id)
                elif not _same(pending_actual[check.id], check.actual, window):
                    verdict.errors.append("changed-pending:" + check.id)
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
    pending = {check.id for check in checks if check.status == "pending"}
    verdict.errors += ["not-run:" + name for name in pending_actual if name not in pending]
    return verdict


def _verdict_ids(checks, expected, prefix, mode):
    known = [k for k in expected.get("knownFailures", []) if k["check"].startswith(prefix + ".")]
    current = {k: v for k, v in expected.get("pendingActual", {}).items() if k.startswith(prefix + ".")}
    return judge(checks, known, mode, None, current).errors


def compare_mbox(original, result, expected, mode="development"):
    """original: the message as bytes, or None for a source that is not an mbox. result: None when missing."""
    return _verdict_ids(check_mbox(original, result, expected), expected, "mbox", mode)


def compare_pst(dump, expected, mode="development"):
    """dump: one entry of the validator's "messages", or None when the message is missing."""
    return _verdict_ids(check_pst(dump, expected), expected, "pst", mode)


_KEYS = {
    "": {"description", "class", "pst", "visible", "recoverable", "recipients", "attachments", "mbox", "outcome",
         "knownFailures", "pendingActual", "match", "native", "deleted"},
    "mbox": {"headers", "structure", "parts", "protected", "state"},
    "part": {"type", "text", "sha256", "name", "disposition", "damaged", "message"},
    "attachment": {*CORE_ATTACHMENT, "charset", "created", "modified", "sha256", "sha256AsOutlook", "message", "inReport", "nameMadeUp"},
    "known": {"check", "expected", "actual", "finding", "stage"},
    "protected": {"part", "sha256"},
    "change": {"check", "value", "reason"},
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
        if set(value.get("state", {})) - set(STATE_BITS) - {"keywords", "status2", "otherBits"}:
            raise ValueError("unknown state in expectation")

    keys("", expected)
    _refuse_run_time([{k: v for k, v in expected.items() if k not in ("knownFailures", "pendingActual")},
                      [entry.get("expected") for entry in expected.get("knownFailures", [])]])
    mbox(expected.get("mbox", {}))
    for attachment in _pending(expected.get("attachments", []))[0]:
        keys("attachment", attachment)
        validate(attachment.get("message", {}))
        if attachment.get("inReport") and not expected.get("recoverable"):
            raise ValueError("inReport needs recoverable texts, or a lost part would not be seen")
    names = [entry.get("check") for entry in expected.get("knownFailures", [])]
    if len(names) != len(set(names)):
        raise ValueError("the same check is recorded twice in knownFailures")
    for entry in expected.get("knownFailures", []):
        if set(entry) != _KEYS["known"]:
            raise ValueError("a known failure needs exactly: " + ", ".join(sorted(_KEYS["known"])))


def _refuse_run_time(expectations):
    if '"runTime"' in json.dumps(expectations):
        raise ValueError("runTime describes a value of today, never an expectation")


def validate_changes(changes):
    for change in changes:
        if set(change) != _KEYS["change"] or not change["reason"]:
            raise ValueError("a change by Outlook needs exactly: check, reason, value")
    if len({change["check"] for change in changes}) != len(changes):
        raise ValueError("the same check is changed twice")
    _refuse_run_time(changes)


def apply_changes(checks, changes):
    """Checks of a mail that Outlook changed itself before the converter saw it: [{check, value, reason}].

    The value Outlook stored replaces the one from the original. Returns (checks, IDs of changes that no check used)."""
    validate_changes(changes)
    wanted = {change["check"]: change["value"] for change in changes}
    out, used = [], set()
    for check in checks:
        if check.id in wanted and check.status in ("pass", "fail", "pending"):
            value = wanted[check.id]
            if value != check.expected:  # Otherwise Outlook changed nothing, and the entry is reported as unused.
                used.add(check.id)
            found = check.actual if check.status != "pass" else check.expected
            # Rule: mbox-final-line-break
            again = check.id == "pst.0x1000" and isinstance(value, str) and found == check.expected == value + "\n"
            check = Check(check.id, "pass" if value == found or again else "fail", value, found)
        out.append(check)
    return out, [name for name in wanted if name not in used]


def require_complete(expected, inner=False):
    """Every message must state the same core facts. What is not stated could be lost without a failure."""
    if expected.get("deleted"):  # A mail its owner deleted: only that it does not come back is checked.
        if set(expected) != {"description", "outcome", "deleted", "match"}:
            raise ValueError("a deleted mail states exactly description, outcome, deleted and match")
        return
    wanted = {"class", "pst", "visible", "recipients", "attachments"}
    if not inner:
        wanted |= {"description", "outcome", "recoverable", "mbox", "knownFailures"}
    missing = [f"{key}" for key in sorted(wanted) if key not in expected]
    pst = {_property_key(key): value for key, value in expected.get("pst", {}).items()}
    missing += [f"pst.{key}" for key in CORE_PROPERTIES if _property_key(key) not in pst]
    flags = pst.get("0X0E07")
    if isinstance(flags, dict) and flags.get("mask", 0) & CORE_MASK != CORE_MASK:
        missing.append("pst.0x0E07 bits")
    if not inner:
        missing += [f"mbox.{key}" for key in ("headers", "structure", "parts", "state")
                    if key not in expected.get("mbox", {})]
    for i, entry in enumerate(_pending(expected.get("attachments", []))[0]):
        fields = ["name", "flags", "hidden"] if "message" in entry else [*CORE_ATTACHMENT, "sha256"]
        missing += [f"attachments[{i}].{key}" for key in fields if key not in entry]
        if "message" in entry:
            try:
                require_complete(entry["message"], True)
            except ValueError as error:
                missing.append(f"attachments[{i}].message: {error}")
    if missing:
        raise ValueError("the expectation does not state " + ", ".join(missing))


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
        self.boundary, self.closed = self.parameters.pop("boundary", None), True
        if decode_words(self.parameters.get("name", "")) in ("", self.name):  # Rule: repeated-file-name
            self.parameters.pop("name", None)
        self.stated_charset = self.parameters.pop("charset", "").lower() or None
        self.charset = self.stated_charset or "us-ascii"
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
        self.closed = end < len(lines)
        for i, line in enumerate(lines[:end]):
            stop = lines[i + 1].start() if i + 1 < len(lines) else len(self.body)
            # The line break before a boundary belongs to the boundary. Without a closing boundary
            # the last one may be the mbox format's own. Rule: mbox-final-line-break.
            self.children.append(Entity(re.sub(rb"\r?\n\Z", b"", self.body[line.end():stop])))
        if lines:
            after = self.body[lines[end].end():] if end < len(lines) else b""
            self.outside = [_loose_text(self.body[:lines[0].start()]), _loose_text(after)]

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
        """Whether this is text to read. A part with a file name or marked as attachment is a file, and exact."""
        return self._readable() and not self.name and self.disposition != "attachment"

    def _readable(self):
        return self.type.startswith("text/") or (self.type.startswith("message/") and self.message is None)

    def content(self, as_text=None):
        """(value, error): text for text parts, SHA-256 for the rest. Rules: text-charset, text-line-endings."""
        data, error = self.decoded()
        if not (self.is_text() if as_text is None else as_text and self._readable()):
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
    """Rule: blank-lines-outside-parts."""
    return data.decode("utf-8", "replace").replace("\r\n", "\n").strip("\n")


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
    out, name, address, comment, saw = [], "", None, [], False
    tokens = re.findall(r'"(?:\\.|[^"\\])*"|\((?:\\.|[^()\\])*\)|<[^<>]*>|[,:;]|[^",:;<>()]+', text)
    if "".join(tokens) != text:
        return text

    def finish():
        nonlocal name, address, comment, saw
        plain = decode_words(name.strip())
        if address is None:
            address, plain = plain, comment.pop(0) if comment else ""
        if saw or comment:
            out.append(f"{json.dumps(plain, ensure_ascii=False)} <{address}>" + "".join(f" ({c})" for c in comment))
        name, address, comment, saw = "", None, [], False

    for token in tokens:
        if token[0] == '"':
            name, saw = name + re.sub(r"\\(.)", r"\1", token[1:-1]), True
        elif token[0] == "(":
            comment.append(decode_words(token[1:-1]))
            saw = saw or address is None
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


# What Thunderbird shows for its own keys. The mail of the corpus comes without settings that give them other names.
STANDARD_TAGS = {"$label1": "Important", "$label2": "Work", "$label3": "Personal", "$label4": "To Do", "$label5": "Later"}


def tag_name(key):
    """The category of a keyword: a standard tag, or "cmtag" and the UTF-8 bytes of the name, "_hh" for all but a-z and 0-9."""
    if key in STANDARD_TAGS:
        return STANDARD_TAGS[key]
    key = re.sub(r"(?<=.)__[0-9a-f]{8}$", "", key) if key.startswith("cmtag") else key  # tells tags with one name apart
    if re.fullmatch(r"cmtag(?=.*_)(?:[a-z0-9]|_[0-9a-f]{2})+", key):
        try:
            return re.sub(rb"_(..)", lambda m: bytes.fromhex(m[1].decode()), key[5:].encode()).decode()
        except UnicodeDecodeError:
            pass
    return key


def _state(entity):
    def number(name):
        try:
            return int((entity.header(name) or "0").strip(), 16)
        except ValueError:
            return -1
    status = number("x-mozilla-status")
    state = {name: bool(status & bit) for name, bit in STATE_BITS.items()}
    state["otherBits"] = status & ~sum(STATE_BITS.values()) if status >= 0 else -1
    state["status2"] = number("x-mozilla-status2")
    state["keywords"] = [tag_name(key) for key in (entity.header("x-mozilla-keys") or "").split()]
    return state


def _added_location(entity, part):
    """Rule: added-location. The link must be in the HTML as it is written, and must not fit any Content-ID that way."""
    place, mark = _headers(part).get("content-location", []), _headers(part).get("x-continumail-added", [])
    if len(place) != 1 or len(mark) != 1 or not place[0].startswith("cid:"):
        return False
    number = (part.header("content-id") or "").strip().strip("<>")
    ids = [(leaf.header("content-id") or "").strip().strip("<>") for leaf in entity.leaves()]
    html = [leaf.decoded()[0].lower() for leaf in entity.leaves() if leaf.type == "text/html"]
    proof = hashlib.sha256(f"{number}\n{place[0]}\n".encode() + part.decoded()[0]).hexdigest()
    return (mark[0] == f"content-location; sha256={proof}" and place[0][4:] not in ids
            and any(place[0].lower().encode() in text for text in html))


def _drop_added_copies(entity):
    """Rule: added-copy. Outlook shows the first picture that fits a link and Thunderbird the last. The last part of the
    mail may repeat the first one, when it is needed, has a proof, and is shown in the text only."""
    for container in entity.containers():
        seen = set()
        while container.type == "multipart/related" and len(container.children) > 1:
            copy, rest = container.children[-1], container.children[:-1]
            place, mark = _headers(copy).get("content-location", []), _headers(copy).get("x-continumail-added", [])
            if len(place) != 1 or len(mark) != 1 or copy.header("content-id") or copy.disposition != "inline" or place[0] in seen:
                break
            data, link = copy.decoded()[0], place[0]

            def number(part):
                return (part.header("content-id") or "").strip().strip("<>")
            files = [part for part in rest if not part.children and "x-continumail-added" not in _headers(part)]
            shown = [part for part in files if "cid:" + number(part) == link or _headers(part).get("content-location") == [link]]
            html = [leaf.decoded()[0].lower() for part in rest for leaf in part.leaves() if leaf.type == "text/html"]
            if (mark[0] != "copy; sha256=" + hashlib.sha256(f"\n{link}\n".encode() + data).hexdigest()
                    or all(part.decoded()[0] != data for part in files) or not any(link.lower().encode() in text for text in html)
                    or shown and shown[-1].decoded()[0] == data):
                break
            seen.add(link)
            container.children.pop()


def _part_facts(entity, part, top, as_text):
    """What is compared for one leaf. The value of each fact is (value, reader error)."""
    text, error = part.content(as_text)
    if top and part is entity and as_text:
        text = text[:-1] if text.endswith("\n") else text  # Rule: mbox-final-line-break
    extra = dict(part.parameters)
    if part.stated_charset and not as_text:
        extra["charset"] = part.stated_charset
    extra.update({"disposition " + key: value for key, value in part.disposition_parameters.items()})
    facts = {"type": (part.type, None), "content": (text, error), "name": (part.name, None),
             "disposition": (part.disposition or None, None), "parameters": (extra, None)}
    if part is not entity:  # The headers of the message itself are compared as message headers.
        ours = ("content-location", "x-continumail-added") if _added_location(entity, part) else ()
        facts.update({f"header[{name}]": (values, None) for name, values in _headers(part).items() if name not in ours})
    return facts


def _outside(containers):
    return [[place, text] for c in containers for place, text in zip(("before", "after"), c.outside) if text]


def _container_facts(entity, container):
    encoding = (container.header("content-transfer-encoding") or "7bit").strip().lower()
    return {
        "parameters": {**container.parameters, **({"charset": container.stated_charset}
                                                  if container.stated_charset else {})},
        "disposition": [container.disposition, container.name, container.disposition_parameters],
        # Rule: container-transfer-encoding
        "encoding": None if encoding in ("7bit", "8bit", "binary") else encoding,
        "headers": _headers(container) if container is not entity else {},  # The message's own are compared above.
    }


def _protected(entity, path):
    """SHA-256 of the raw entity, or of the whole body for an empty path. Rule: canonical-line-endings."""
    found = entity.find(path) if path else entity
    if found is None:
        return ABSENT
    raw = re.sub(rb"\r?\n", b"\r\n", found.raw if path else found.body)
    if not path:
        raw = re.sub(rb"(\r\n)*\Z", b"\r\n", raw, count=1)  # Both DKIM body forms ignore blank lines at the end.
    return hashlib.sha256(raw).hexdigest()


def _gone(name, message):
    return Check(name, "pass" if message is None else "fail", ABSENT, ABSENT if message is None else "present")


def check_mbox(original, result, expected):
    validate(expected)
    if expected.get("deleted"):
        return [_gone("mbox.message", result)]
    if result is None:
        return [Check("mbox.message", "fail", "present", ABSENT)]
    source = None if original is None else Entity(original)
    return ([Check("mbox.message", "pass")]
            + _check_entity(source, Entity(result), expected.get("mbox", {}), "mbox", True))


def _check_entity(source, target, want, prefix, top):
    checks = []
    if not source or not any(_headers(leaf).get("x-continumail-added") for leaf in source.leaves()):
        _drop_added_copies(target)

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
    for name in dict.fromkeys([*in_source, *stated, *in_target]):
        wanted, found = stated.get(name, in_source.get(name, ABSENT)), in_target.get(name, ABSENT)
        if name == "mime-version" and wanted == ABSENT and found == ["1.0"]:
            continue  # Rule: implicit-mime-defaults
        compare(f"header[{name}]", wanted, found)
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
    containers = target.containers()
    if source:
        originals = source.containers()
        wanted, found = ([_container_facts(entity, c) for c in entity.containers()] for entity in (source, target))
        for before, after, group in zip(wanted, found, containers):
            if (group is not target and group.type == "multipart/related" and "type" not in before["parameters"]
                    and after["parameters"].get("type") == group.children[0].type):
                del after["parameters"]["type"]  # Rule: related-type
        compare("containers", wanted, found)
    else:
        originals = [None] * len(containers)
    # Rule: boundary-repair
    open_before = {i for i, c in enumerate(originals) if c is not None and not c.closed}
    compare("open-multiparts", [], [i for i, c in enumerate(containers) if not c.closed and i not in open_before])
    # Rule: blank-lines-outside-parts
    compare("outside-parts", _outside(c for c in originals if c is not None), _outside(containers))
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
        # What the original is decides how both sides are read: as text, or as a file that is exact.
        as_text = (originals[i].is_text() if source else
                   not entry.get("name") and entry.get("disposition") != "attachment")
        facts = _part_facts(source, originals[i], top, as_text) if source else {}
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
                if hashed and as_text and not _is_hash(source_value):
                    source_value = hashlib.sha256(source_value.encode("utf-8")).hexdigest()
                corpus(f"{name}.content", value, source_value)
            wanted["content"] = value
        if i >= len(results):
            compare(f"{name}.content", wanted.get("content", "present"), ABSENT)
            continue
        found = _part_facts(target, results[i], top, as_text)
        if as_text and not results[i].is_text() and found["content"][1] == "undecodable text":
            found["content"] = results[i].content(False)  # The text became a file: a difference, not an unreadable text.
        if structure_checked:
            wanted.pop("type", None)
        message = originals[i].message if source else None
        embedded = message is not None or "message" in entry
        if embedded:
            wanted.pop("content", None)  # Compared inside instead: its own boundaries may change.
        added = [k for k in found if source and k.startswith("header[") and k not in wanted]
        for key in [*wanted, *added]:
            value, (actual, error) = wanted.get(key, ABSENT), found.get(key, (ABSENT, None))
            if key == "content" and hashed and as_text and not _is_hash(actual):
                actual = hashlib.sha256(actual.encode("utf-8")).hexdigest()
            # A damaged original may stay damaged, but what can be read from it must be the same.
            compare(f"{name}.{key}", value, actual, None if entry.get("damaged") else error)
        if embedded:
            if results[i].message is None:
                compare(f"{name}.message", "message", results[i].type)
            else:
                checks += _check_entity(message, results[i].message, entry.get("message", {}),
                                        f"{prefix}.{name}.message", False)


def hidden_item_problems(item, sizes):
    """Properties of a hidden item that nobody has explained, or without the stated size: {property key: bytes}."""
    known = {_property_key(key) for key in UNCHECKED_PROPERTIES["hidden"]}
    problems = [f"{key} is not explained" for key in item.get("props", {}) if _property_key(key) not in known]
    for key, size in sizes.items():
        value = item.get("props", {}).get(key)
        found = value.get("size") if isinstance(value, dict) else ABSENT
        if found != size:
            problems.append(f"{key}: expected {size} bytes, found {found}")
    return problems


def _is_hash(value):
    return isinstance(value, str) and re.fullmatch("[0-9a-f]{64}", value) is not None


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
    """The text of an HTML body as it is shown, one line per block. An image is shown as [its source]."""
    HIDDEN = {"head", "style", "script", "title", "template"}
    BLOCKS = {"address", "blockquote", "body", "dd", "div", "dl", "dt", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "li",
              "ol", "p", "pre", "table", "td", "th", "tr", "ul"}

    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.out, self.hidden, self.exact = [], [], 0

    def handle_starttag(self, tag, attributes):
        if tag in self.HIDDEN:
            self.hidden.append(tag)
        elif tag == "body":
            self.hidden.clear()
        elif tag == "img" and not self.hidden:
            self.out.append(f"[{dict(attributes).get('src')}]")
        elif tag == "br":
            self.out.append("\n")
        self.exact += tag == "pre"
        if tag in self.BLOCKS:
            self.out.append("\0")

    def handle_endtag(self, tag):
        if tag in self.hidden:
            del self.hidden[self.hidden.index(tag):]
        self.exact -= tag == "pre" and self.exact > 0
        if tag in self.BLOCKS:
            self.out.append("\0")

    def handle_data(self, data):
        if self.hidden:
            return
        if self.exact:  # Marked, so that text() leaves this white space alone.
            self.out.append(data.replace("\r\n", "\n").replace(" ", "\1").replace("\n", "\2"))
        else:
            self.out.append(re.sub(r"[ \t\r\n\f]+", " ", data))  # Rule: html-whitespace

    def text(self):
        text = re.sub(" *\n *", "\n", re.sub(" +", " ", "".join(self.out)))
        text = re.sub(" *\0[ \0]*", "\0", text).strip("\0 ")
        return text.replace("\0", "\n").replace("\1", " ").replace("\2", "\n")


def _html_source(props):
    """(the HTML as text, ABSENT when there is none, error)."""
    if "0X1013" not in props:
        return ABSENT, None
    value = props["0X1013"]
    if value is None:
        return "", None
    if _error(value) or "base64" not in value:
        return None, _error(value) or "the dump has no HTML bytes"
    try:
        code_page = int(props.get("0X3FDE") or 0)
        return base64.b64decode(value["base64"]).decode(CODE_PAGES.get(code_page, f"cp{code_page}")), None
    except (ValueError, LookupError, TypeError):
        return None, "the HTML body cannot be decoded with its code page"


def _html(props):
    """(text or None, error) for the HTML body as a user sees it."""
    text, error = _html_source(props)
    if error or text == ABSENT:
        return None, error
    parser = _ShownText()
    parser.feed(text)
    parser.close()
    return parser.text(), None


def _plain(props, kind):
    """The plain body. A delivery report keeps its text in 0x1001. Rule: report-class."""
    plain, report = props.get("0X1000", ABSENT), props.get("0X1001", ABSENT)
    if not str(kind).upper().startswith("REPORT.") or report in (ABSENT, None):
        return plain
    return report if plain in (ABSENT, None, report) else {"0x1000": plain, "0x1001": report}


def _shown(props, kind):
    """(text, error) of the whole body. Outlook shows the HTML body when there is one."""
    text, error = _html(props)
    if text is not None or error:
        return text, error
    plain = _plain(props, kind)
    if plain in (None, ABSENT) and props.get("0X1009") is not None:
        return None, "only an RTF body, which this check cannot read"
    if _error(plain):
        return None, _error(plain)
    return "" if plain in (None, ABSENT) else str(plain).replace("\r\n", "\n"), None


def _same_text(texts, shown):
    """Whether `shown` is exactly these texts in this order, and nothing else. Rule: shown-text-parts."""
    texts = [text.strip("\n") for text in texts]
    return re.fullmatch(r"\n*" + r"\n+".join(map(re.escape, texts)) + r"\n*", shown) is not None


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
    if expected.get("deleted"):
        return [_gone(f"{prefix}.message", message)]
    if message is None:
        return [Check(f"{prefix}.message", "fail", "present", ABSENT)]
    checks = [Check(f"{prefix}.message", "pass")] if prefix == "pst" else []
    problem = message.get("error")
    checks.append(Check(f"{prefix}.readable", "unverified" if problem else "pass", "readable", problem))

    def compare(name, value, actual, error=None, pending=False):
        status = "unverified" if error else "pending" if pending else "pass" if value == actual else "fail"
        checks.append(Check(f"{prefix}.{name}", status, value, error or actual))

    kind = message.get("class", ABSENT)
    if "class" in expected:
        value, pending = _pending(expected["class"])
        compare("class", value, value if _same_class(value, kind) else kind, _error(kind), pending)

    props = {_property_key(k): v for k, v in message.get("props", {}).items()}
    stated = {_property_key(k): (k, v) for k, v in expected.get("pst", {}).items()}
    for key, wanted in stated.values():
        value, pending = _pending(wanted)
        actual = _plain(props, kind) if key == "0x1000" else props.get(_property_key(key), ABSENT)
        error = _error(actual)
        if isinstance(value, dict) and "fields" in value and isinstance(actual, str) and actual:
            _check_fields(key, value["fields"], header_fields(actual.encode("utf-8")), compare)
            continue
        if key == "0x1013":
            actual, error = _html_source(props)
        elif not error:
            value, actual = _comparable(key, value, actual)
        if key in ("0x1000", "0x1013") and isinstance(actual, str) and isinstance(value, str):
            actual, value = actual.replace("\r\n", "\n"), value.replace("\r\n", "\n")  # Rule: text-line-endings
        compare(key, value, actual, error, pending)
        if key == "0x0037" and not error and isinstance(value, str) and isinstance(props.get("0X0037"), str):
            compare("0x0037.prefix", _SUBJECT_PREFIX.match(value)[0], _stored_prefix(props["0X0037"]))
    _check_others("message", props, stated, _derived(kind, props, expected), compare)

    if "visible" in expected:
        value, pending = _pending(expected["visible"])
        text, error = _shown(props, kind)
        compare("visible", value, value if not error and _same_text(value, text) else text, error, pending)

    if "recipients" in expected:
        _check_recipients(message, expected["recipients"], compare)
    if "attachments" in expected:
        _check_attachments(message, expected["attachments"], compare, checks, prefix,
                           str(kind).upper().startswith("REPORT."))

    if expected.get("recoverable"):
        haystack = searchable(message)
        for i, value in enumerate(expected["recoverable"]):
            file = value.get("orFile") if isinstance(value, dict) else None
            other = value.get("orProperty", {}) if isinstance(value, dict) else {}
            value = value["text"] if isinstance(value, dict) else value
            found = (any(value in text for text in haystack) or (file is not None and file in haystack)
                     or any(props.get(_property_key(key)) == stored for key, stored in other.items()))
            compare(f"recoverable[{i}]", value, value if found else ABSENT)
    for i, fact in enumerate(expected.get("native", [])):
        checks.append(Check(f"{prefix}.native[{i}]", "native", fact, "only a mail client can show this"))
    return checks


def _same_class(wanted, actual):
    """Rules: class-case, report-class."""
    wanted, actual = str(wanted).upper(), str(actual).upper()
    return wanted == actual or (actual == "IPM.NOTE" and re.fullmatch(r"REPORT\..+\.(NDR|DELAYED\.DR)", wanted) is not None)


# MS-OXCMSG 2.2.1.10: a prefix is one to three letters, a colon and a space.
_SUBJECT_PREFIX = re.compile(r"(?:[^\W\d_]{1,3}: )?")


def _stored_prefix(raw):
    """The prefix that the two marker characters point out. The second one is the length of the prefix plus one."""
    return raw[2:ord(raw[1]) + 1] if raw[:1] == "\x01" and len(raw) > 1 else ""


def one_off_entry(name, address, flags):
    """MS-OXCDATA 2.2.5.1: a recipient that is not in an address book."""
    return (bytes(4) + bytes.fromhex("812B1FA4BEA310199D6E00DD010F5402") + struct.pack("<HH", 0, flags)
            + "".join(text + "\0" for text in (name or address, "SMTP", address)).encode("utf-16-le"))


def _entry_hashes(people, as_list):
    """SHA-256 of the entry of one person, or of a list (MS-OXCDATA 2.3.3), with and without address book lookup."""
    found = []
    for flags in (0x8001, 0x9001):
        entries = [one_off_entry(name, address, flags) for name, address in people]
        data = entries[0]
        if as_list:
            body = b"".join(struct.pack("<I", len(e)) + e + bytes(-len(e) % 4) for e in entries)
            data = struct.pack("<II", len(entries), len(body)) + body
        found.append(hashlib.sha256(data).hexdigest())
    return found


def _comparable(key, value, actual):
    """Both sides of one property in the form in which they are compared."""
    if value == "" and actual in (ABSENT, None):
        return value, ""  # Rule: empty-text-property
    if actual is None:
        return value, EMPTY
    if isinstance(value, dict):
        if "mask" in value:
            bits = {"mask": value["mask"], "value": actual & value["mask"]} if isinstance(actual, int) else ABSENT
            return value, bits
        if "anyOf" in value:
            return value, value if actual in value["anyOf"] else actual
        if "people" in value and isinstance(actual, dict):
            return value, value if actual.get("sha256") in _entry_hashes(value["people"], True) else actual
        if "texts" in value and isinstance(actual, str):
            return value, value if _same_text(value["texts"], actual.replace("\r\n", "\n")) else actual
        if "headersSha256" in value and isinstance(actual, str):
            return value, value if headers_hash(actual.encode("utf-8")) == value["headersSha256"] else actual
        if value.get("fields") == []:
            return ABSENT, actual
    elif key == "0x0037" and isinstance(actual, str):
        return value, re.sub(r"\A\x01.", "", actual, flags=re.S)  # Rule: subject-prefix-marker
    return value, actual


def header_fields(raw):
    """Every header with its name and value in order. Rule: header-folding. Thunderbird's own X-Mozilla lines are not
    part of the mail; state and mbox headers compare them."""
    return [[name, value] for name, value in Entity(raw).headers if not name.lower().startswith("x-mozilla-")]


def headers_hash(raw):
    """SHA-256 of what header_fields finds."""
    return value_hash(header_fields(raw))


def name_fields(expected, original):
    """The expectation with the fields behind each headersSha256, so that a difference has the name of its field. Together
    the checks of the fields are as strict as the hash. A hash that is not of this mail, or of a mail in it, stays alone."""
    known = {}

    def visit(entity):
        known[headers_hash(entity.raw)] = header_fields(entity.raw)
        for leaf in entity.leaves():
            if leaf.message:
                visit(leaf.message)

    def named(message):
        message = dict(message)
        value = message.get("pst", {}).get("0x007D")
        if isinstance(value, dict) and value.get("headersSha256") in known:
            message["pst"] = {**message["pst"], "0x007D": {**value, "fields": known[value["headersSha256"]]}}
        elif value == ABSENT and not header_fields(original):
            message["pst"] = {**message["pst"], "0x007D": {"fields": []}}
        if isinstance(message.get("attachments"), list):
            message["attachments"] = [{**item, "message": named(item["message"])} if "message" in item else item
                                      for item in message["attachments"]]
        return message
    visit(Entity(original))
    return named(expected)


def _check_fields(key, wanted, found, compare):
    """One check for every field name, and one for the order of the fields that both sides have."""
    def by_name(fields):
        out = {}
        for name, value in fields:
            out.setdefault(name.lower(), []).append([name, value])
        return out
    before, after = by_name(wanted), by_name(found)
    for name in dict.fromkeys([*before, *after]):
        one, other = before.get(name, ABSENT), after.get(name, ABSENT)
        if ABSENT not in (one, other) and [n for n, _ in one] == [n for n, _ in other]:
            one, other = [v for _, v in one], [v for _, v in other]     # the usual case reads better without the name
        compare(f"{key}[{name}]", one, other)
    both = {name for name in before if len(before[name]) == len(after.get(name, []))}
    order = [[n.lower() for n, _ in fields if n.lower() in both] for fields in (wanted, found)]
    compare(f"{key}[order]", *order)


def _derived(kind, props, expected):
    """Values that follow from other facts. Each must be stored, or be named in MAY_BE_ABSENT."""
    people = _pending(expected.get("recipients", []))[0]
    found = {"0x001A": kind, "0x0026": 0, "0x0E17": 0, "0x1080": -1, SIDE_EFFECTS: 0x0171,
             "0x1016": 3 if props.get("0X1013", ABSENT) != ABSENT else 1}
    for key, address in (("0x0064", "0x0065"), ("0x0C1E", "0x0C1F")):
        address = _pending(expected.get("pst", {}).get(address, ABSENT))[0]
        found[key] = ABSENT if address == ABSENT else "SMTP"
    subject = _pending(expected.get("pst", {}).get("0x0037", ""))[0]
    if isinstance(subject, str):
        found["0x0E1D"] = subject[_SUBJECT_PREFIX.match(subject).end():]
    for key, number in (("0x0E04", 1), ("0x0E03", 2), ("0x0E02", 3)):
        found[key] = "; ".join(p["name"] or p["address"] for p in people if p["type"] == number)
    if str(kind).upper().startswith("REPORT.") and "0X1001" in props:
        found["0x1001"] = props["0X1001"]  # Compared as 0x1000.
    return found


def _check_others(kind, props, stated, derived, compare, prefix=""):
    """Every property that no expectation mentions, and every derived one that should be there and is not."""
    unchecked = {_property_key(key) for key in UNCHECKED_PROPERTIES.get(kind, UNCHECKED_PROPERTIES["attachment"])}
    optional = {_property_key(key) for key in MAY_BE_ABSENT.get(kind, ())}
    derived = {_property_key(key): (key, value) for key, value in derived.items()}
    for key in dict.fromkeys([*props, *derived]):
        if key in stated or key in unchecked or (key in optional and key not in props):
            continue
        guid, colon, rest = key.partition(":")
        shown = f"{{{guid}}}:{rest}" if colon else key.replace("0X", "0x", 1)
        name, value = derived.get(key, (shown, ABSENT))
        actual = props.get(key, ABSENT)
        if value == "" and actual in (None, ABSENT):
            actual = ""  # Rule: empty-text-property
        compare(prefix + name, value, EMPTY if actual is None and value is not None else actual, _error(actual))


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
    for i, person in enumerate(actual):
        props = {_property_key(k): v for k, v in person.get("props", {}).items()}
        name, address = person["name"], person["address"]
        # The same facts in the other properties that Outlook may read them from.
        derived = {"0x0C15": person["type"], "0x0FFE": 6, "0x3001": name, "0x3002": "SMTP", "0x3003": address,
                   "0x3900": 0, "0x5FF6": name, "0x5FFD": 1, "0x5FFF": 0}
        for key in ("0x0FFF", "0x5FF7"):
            entry = props.get(_property_key(key))
            if isinstance(entry, dict) and entry.get("sha256") in _entry_hashes([(name, address)], False):
                derived[key] = entry
            else:
                derived[key] = "the name and address of this recipient"
        _check_others("recipient", props, {}, derived, compare, f"recipients[{i}].")


def _check_attachments(message, wanted, compare, checks, prefix, is_report):
    wanted, all_pending = _pending(wanted)
    actual = message.get("attachments", {"error": "the dump has no attachment list"})
    if _error(actual):
        compare("attachments", len(wanted), None, _error(actual))
        return
    if is_report and len(actual) < len(wanted):  # Rule: report-class
        wanted = [entry for entry in wanted if not entry.get("inReport")]
    for i in range(max(len(wanted), len(actual))):
        name = f"attachments[{i}]"
        entry = wanted[i] if i < len(wanted) else None
        found = actual[i] if i < len(actual) else None
        if found is None:
            compare(name, "present", ABSENT, None, all_pending)
            continue
        props = {_property_key(k): v for k, v in found.get("props", {}).items()}
        shown_name, method, inner = _attachment_name(props, found), found.get("method"), found.get("message")
        if entry is None:
            compare(name, ABSENT, {"name": shown_name, "method": method, "sha256": found.get("sha256")},
                    None, all_pending)
            continue
        fields = {"name": shown_name}
        fields.update({field: props.get(_property_key(key), ABSENT) for field, key in ATTACHMENT_FIELDS.items()})
        stated = {_property_key("0x3707")}
        for field, found_value in fields.items():
            if field in entry:
                value, pending = _pending(entry[field])
                compare(f"{name}.{field}", value, EMPTY if found_value is None and field != "name" else found_value,
                        _error(found_value), pending or all_pending)
                stated.add(_property_key(ATTACHMENT_FIELDS.get(field, "0x3707")))
        derived = {"0x3705": 5 if "message" in entry else 1}
        if isinstance(shown_name, str):
            derived["0x3703"] = ntpath.splitext(shown_name)[1]
            if method != 5:
                derived["0x3001"] = shown_name
                short = props.get("0X3704")
                derived["0x3704"] = short if short in (shown_name, _short_name(shown_name)) else shown_name
        if entry.get("nameMadeUp"):
            derived[MADE_UP_NAME] = shown_name
        if method == 5 and "0X3707" not in props:
            stated.add("0X3001")  # Compared as the name.
        elif method == 5:
            derived["0x3001"] = shown_name
        _check_others("attached mail" if method == 5 else "attachment", props, stated, derived, compare, name + ".")
        if "sha256" in entry:
            digest = found.get("sha256")
            missing = None if isinstance(digest, str) else "the dump has no attachment hash"
            # Outlook folds the one Content-Type line of a signed mail in its own way. Both hashes are of known bytes.
            if entry.get("mimeType") == "multipart/signed" and digest == entry.get("sha256AsOutlook"):
                digest = entry["sha256"]
            compare(f"{name}.content", entry["sha256"], digest, _error(found) or _error(digest) or missing,
                    all_pending)
        if "message" in entry:
            if _error(found) or _error(inner):
                compare(f"{name}.message", "message", None, _error(found) or _error(inner))
            elif inner is None:
                compare(f"{name}.message", "message",
                        {"method": method, "sha256": found.get("sha256"), "size": found.get("size")}, None, all_pending)
            else:
                checks += check_pst(inner, entry["message"], f"{prefix}.{name}.message")


def _short_name(name):
    """The 8.3 form as Outlook writes it. Rule: short-file-name."""
    stem, extension = ntpath.splitext(name)
    return stem.replace(" ", "")[:8] + extension[:4]


def _attachment_name(props, found):
    """The name Outlook shows. Rule: attached-mail-name."""
    name = next((props[k] for k in ("0X3707", "0X3704") if props.get(k) is not None), None)
    if name is None and found.get("method") == 5 and isinstance(props.get("0X3001"), str):
        return re.sub(r" \(\d+ (?:bytes|KB|MB)\)\Z", "", props["0X3001"])
    return name
