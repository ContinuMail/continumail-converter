# SPDX-License-Identifier: GPL-3.0-or-later
"""Compare four controlled Gmail messages locally. See README.md."""
import argparse
import csv
import json
from email import policy
from email.parser import BytesHeaderParser
from unicodedata import normalize

PATTERNS = {"inbox": "AB", "archived": "CD", "opened": "AC",
            "unread": "BD", "starred": "AD"}
SUBJECTS = {"CM-Test-" + key: key for key in "ABCD"}


def controls(stream):
    # Only accept a small dedicated test export. Never print raw mail or exceptions.
    header = None
    for line in stream:
        if line.startswith(b"From "):
            header = bytearray()
        elif header is not None:
            if line in (b"\n", b"\r\n"):
                msg = BytesHeaderParser(policy=policy.default).parsebytes(bytes(header))
                header = None
                subject = str(msg.get("Subject", "")).strip()
                if subject not in SUBJECTS or len(msg.get_all("Subject")) != 1:
                    raise ValueError
                fields = msg.get_all("X-Gmail-Labels", [])
                if len(fields) != 1 or fields[0].defects:
                    raise ValueError
                names = next(csv.reader([str(fields[0])], skipinitialspace=True, strict=True))
                yield SUBJECTS[subject], {normalize("NFC", n.strip()) for n in names if n.strip()}
            else:
                header.extend(line)
                if len(header) > 65536:
                    raise ValueError
    if header is not None:
        raise ValueError


def compare(stream):
    rows = list(controls(stream))
    if sorted(k for k, _ in rows) != list("ABCD"):
        raise ValueError
    by_key = dict(rows)
    names = set.union(*by_key.values())
    result = {}
    for role, pattern in PATTERNS.items():
        matches = [n for n in names if "".join(k for k in "ABCD" if n in by_key[k]) == pattern]
        result[role] = matches[0] if len(matches) == 1 else None
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mbox")
    args = parser.parse_args()
    try:
        with open(args.mbox, "rb") as stream:
            if stream.seek(0, 2) > 4 * 1024 * 1024:
                raise ValueError
            stream.seek(0)
            candidates = compare(stream)
    except (OSError, ValueError, csv.Error):
        parser.error("Expected a small Takeout mbox with exactly the four test messages.")
    print(json.dumps(candidates, ensure_ascii=False, indent=2))
