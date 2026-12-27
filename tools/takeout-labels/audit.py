# SPDX-License-Identifier: GPL-3.0-or-later
"""Compare public Takeout tables against ContinuMail. No mailbox or credentials."""
import argparse
import json
import re
import sys
from pathlib import Path
from unicodedata import normalize
from urllib.request import urlopen

SOURCES = {
    "bichon": ("rustmailer/bichon", "dd87975a0fb0c837b0262a5c4e48dd75f018533e",
               "crates/cli/src/mbox/gmail.rs"),
    "herold": ("hanshuebner/herold", "559e9ddb26816ff5b7096b52795129f01cfe4dfd",
               "internal/import/gmail/labels.go"),
}
CODES = dict(zip(
    "English French Spanish Italian Portuguese German Dutch Swedish Danish Norwegian Finnish Polish Czech Hungarian Romanian Russian Ukrainian Turkish Greek".split(),
    "en fr es it pt de nl sv da no fi pl cs hu ro ru uk tr el".split(), strict=True))


def bichon(source):
    block = source.split("static STATUS_LABELS:", 1)[1].split("];", 1)[0].split(".into_iter()", 1)[0]
    rows = re.findall(r'// (\w+)[^\n]*\n\s*"([^"]+)",\s*"([^"]+)",\s*"([^"]+)"', block)
    return {CODES[name]: dict(opened=o, unread=u, archived=a) for name, o, u, a in rows}


def herold(source):
    result = {}
    for code, block in re.findall(r'"([a-z-]+)":\s*\{([^}]+)\}', source):
        names = re.findall(r'SystemLabel(Unread|Opened):\s*"([^"]+)"', block)
        if names:
            result[code] = {k.lower(): v for k, v in names}
    return result


def compare(source, tables):
    for line in source.splitlines():
        parts = line.strip().split("|")
        if len(parts) != 6 or parts[1] not in ("+", "?", "-"):
            continue
        code, _, unread, _, _, others = parts
        for role in ("unread", "opened", "archived"):
            suggestions = {}
            for project, table in tables.items():
                row = table.get(code, table.get(code.split("-")[0], {}))
                if role in row:
                    suggestions[project] = row[role]
            if not suggestions:
                continue
            def key(s):
                return normalize("NFC", s).casefold()
            local = {key(unread)} if role == "unread" else {key(s) for s in others.split(";")}
            values = {key(v) for v in suggestions.values()}
            if not values <= local:
                yield dict(locale=code, role=role, candidates=suggestions,
                           conflict=len(values) > 1 or bool(role == "unread" and unread))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--latest", action="store_true", help="check current main branches")
    args = parser.parse_args()
    tables = {}
    for name, (repo, commit, path) in SOURCES.items():
        url = f"https://raw.githubusercontent.com/{repo}/{'main' if args.latest else commit}/{path}"
        with urlopen(url, timeout=30) as response:
            data = response.read(1_000_000).decode()
        table = (bichon if name == "bichon" else herold)(data)
        if len(table) < (19 if name == "bichon" else 8) or table["en"]["unread"] != "Unread":
            raise ValueError(f"Check the upstream format at {url}")
        tables[name] = table
        print(f"{name}: {len(table)} locales from {url}", file=sys.stderr)
    root = Path(__file__).resolve().parents[2]
    source = (root / "src/Mail2Pst.Core/Parsing/Mime/GmailLabels.cs").read_text(encoding="utf-8-sig")
    rows = list(compare(source, tables))
    print(json.dumps(rows, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
