# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Reads what the converter keeps of the original of a mail (property 0x6610), without the converter's own code.

The value: "CMK2", 32 bytes that only the converter reads, 8 bytes to find damage (the start of the SHA-256 of those 32 and
of everything between these 8 and the compressed text), SHA-256 of the original, then numbers of 7 bits per byte,
lowest first: length of the original, length of the text that is kept, number of files left out. For each file: its place
in the kept text, its number in the PST, the characters of Base64 in a line (0: the bytes as they are), and one byte
that is 1 when lines end in LF alone. The rest is the kept text, compressed with zlib. A mail that is attached to another
one is left out too. It has an original of its own, with every byte, in the message in the attachment.
"""

import base64
import hashlib
import io
import re
import zlib

STATE = (b"x-mozilla-status", b"x-mozilla-status2", b"x-mozilla-keys", b"x-continumail-historical-gmail-labels")
VOLATILE = ("0x3007", "0x3008", "0x300B", "0x0E08", "0x0071", "0x0E06",   # times, sizes, random keys
            "0x67F2", "0x67F3")                                                 # and row numbers of this PST
SIZES = ("0x0E20", "0x3701", "0x6604")   # of an attached mail and the mail around it. The original in it counts.


def digest(data):
    return hashlib.sha256(data).hexdigest()


def without_state(mail):
    """The mail without the header lines in which a mailbox keeps read marks and tags."""
    kept, state, position = [], False, 0
    for match in re.finditer(rb"[^\n]*\n|[^\n]+", mail):
        line = match[0]
        if not line.strip(b"\r\n"):
            break
        if line[:1] not in b" \t":
            state = line.split(b":")[0].strip().lower() in STATE and b":" in line
        if not state:
            kept.append(line)
        position = match.end()
    return b"".join(kept) + mail[position:]


def entries(mbox):
    """The mails of an mbox, each without its separator, quoting and state."""
    found = []
    for line in re.findall(rb"[^\n]*\n|[^\n]+", mbox):
        if line.startswith(b"From "):
            found.append([])
        else:
            found[-1].append(line[1:] if re.match(rb">+From ", line) else line)
    return [without_state(b"".join(lines[:-1])) for lines in found]


def problem(message, original, attached=False):
    """What is wrong with the kept original, or None. The files are not in the dump, but their hashes are."""
    entry = message["props"].get("0x6610")
    if not entry:
        return "no original is kept"
    data = io.BytesIO(base64.b64decode(entry["base64"]))
    if data.read(4) != b"CMK2":
        return "unknown format"
    seal, check = data.read(32), data.read(8)
    stated = data.read(32)

    def number():
        value = shift = 0
        while True:
            byte = data.read(1)[0]
            value |= (byte & 127) << shift
            shift += 7
            if byte < 128:
                return value

    length, rest_length, count = number(), number(), number()
    holes = [(number(), number(), number(), data.read(1) == b"\1") for _ in range(count)]
    if hashlib.sha256(seal + data.getvalue()[44:data.tell()]).digest()[:8] != check:
        return "the check of the value does not fit"
    rest = zlib.decompress(data.read())
    wanted = original if attached else without_state(original)
    if (len(wanted), digest(wanted), len(rest)) != (length, stated.hex(), rest_length):
        return "length or hash differ from the original"
    made, at = b"", 0
    for place, number_of_file, line, lf in holes:
        made += rest[at:place]
        at = place
        stored = message["attachments"][number_of_file]
        text = wanted[len(made):]
        if stored["method"] == 5:
            size, sha256 = stated_by(stored["message"])
            if line or lf or size is None or digest(text[:size]) != sha256:
                return f"attached mail {number_of_file} is not the one of the original"
            wrong = problem(stored["message"], text[:size], attached=True)
            if wrong:
                return f"attached mail {number_of_file}: {wrong}"
            made += text[:size]
            continue
        end = b"\n" if lf else b"\r\n"
        if line:
            coded = (stored["size"] + 2) // 3 * 4
            text = text[:coded + (coded - 1) // line * len(end)]
            content = base64.b64decode(b"".join(text.split(end)))
            again = base64.b64encode(content)
            if text != end.join(again[i:i + line] for i in range(0, len(again), line)):
                return f"file {number_of_file} does not give the text in the mail"
        else:
            # Without the number of lines the length in the mail is not known when the ends differ.
            sizes = range(len(text) + 1) if lf else [stored["size"]]
            text = next((text[:n] for n in sizes if n + (text.count(b"\n", 0, n) if lf else 0) == stored["size"]
                         and digest(text[:n].replace(b"\n", b"\r\n") if lf else text[:n]) == stored["sha256"]), b"")
            content = text.replace(b"\n", b"\r\n") if lf else text
        if digest(content) != stored["sha256"]:
            return f"file {number_of_file} is not the one of the PST"
        made += text
    return None if made + rest[at:] == wanted else "the kept text is not that of the original"


def stated_by(message):
    """Length and hash of the original that a message has."""
    entry = message["props"].get("0x6610")
    data = base64.b64decode(entry["base64"]) if entry else b""
    if data[:4] != b"CMK2":
        return None, None
    size = shift = 0
    for byte in data[76:]:
        size |= (byte & 127) << shift
        shift += 7
        if byte < 128:
            break
    return size, data[44:76].hex()


def attached_mails(message):
    """Every mail in the message, also those inside of others."""
    for file in message["attachments"]:
        if file["method"] == 5:
            yield file["message"]
            yield from attached_mails(file["message"])


def rest(message, path=""):
    """Every other value of the message, by its place. These must be the same with and without an original."""
    people = [{**one, "props": {k: v for k, v in one["props"].items() if k not in VOLATILE}} for one in message["recipients"]]
    found = {path + "recipients": people, path + "class": message["class"], path + "folder": message.get("folder")}
    mails = any(file["method"] == 5 for file in message["attachments"])
    for name, value in message["props"].items():
        if name != "0x6610" and name not in VOLATILE and not (mails and name in SIZES):
            found[path + name] = value
    for i, file in enumerate(message["attachments"]):
        for name, value in file.items():
            if name == "message" and isinstance(value, dict):
                found.update(rest(value, f"{path}file{i}/"))
            elif name == "props":
                found.update({f"{path}file{i}.{key}": v for key, v in value.items()
                              if key not in VOLATILE and not (file["method"] == 5 and key in SIZES)})
            else:
                found[f"{path}file{i}.{name}"] = value
    return found


def differences(one, other):
    one, other = rest(one), rest(other)
    return sorted(key for key in one.keys() | other.keys() if one.get(key) != other.get(key))
