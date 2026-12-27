# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Makes a case smaller while the same finding stays. It knows nothing of what a case means: it takes things out of the
JSON and keeps each change after which the finding is still there. A case that cannot be written any more is refused."""

import copy
import json
import sqlite3
import time

FIXED = {"generator", "seed", "family", "options", "oneWay", "id", "k", "sub"}


def places(value, path=()):
    """Every list and object in the case, the outer ones first."""
    level = [(path, value)]
    while level:
        below = []
        for at, item in level:
            if isinstance(item, (dict, list)):
                yield at, item
                keys = item if isinstance(item, dict) else range(len(item))
                below += [((*at, key), item[key]) for key in keys]
        level = below


def get(case, path):
    for key in path:
        case = case[key]
    return case


def smaller(case, wanted, minutes=1.5, runs=120, item=""):
    """(case, number of runs). `wanted(case)` says whether the finding is still there."""
    end, count = time.monotonic() + minutes * 60, 0

    def good(candidate):
        nonlocal count
        if count >= runs or time.monotonic() > end:
            return False
        count += 1
        try:
            return wanted(candidate)
        except (KeyError, IndexError, TypeError, ValueError, StopIteration, OSError, sqlite3.Error):
            return False

    def attempt(change):
        nonlocal case
        candidate = copy.deepcopy(case)
        try:
            change(candidate)
        except (KeyError, IndexError, TypeError):
            return False
        if candidate != case and good(candidate):
            case = candidate
            return True
        return False

    if item:
        attempt(lambda c: only(c, item))
    before = None
    while before != case and count < runs and time.monotonic() < end:
        before = copy.deepcopy(case)
        for path in [p for p, _ in places(case)]:
            try:
                value = get(case, path)
            except (KeyError, IndexError, TypeError):
                continue                        # It went with something around it.
            if isinstance(value, list) and value:
                shorten(value, path, attempt)
            elif isinstance(value, dict):
                for key in [k for k in value if k not in FIXED and not (path and path[-1] == "date" and k in "sz")]:
                    attempt(lambda c, p=path, k=key: get(c, p).pop(k))
                if value.get("k") == "multi":
                    for i in range(len(value.get("parts", []))):
                        if attempt(lambda c, p=path, n=i: replace(c, p, get(c, p)["parts"][n])):
                            break
        for path, value in [(p, v) for p, v in strings(case) if len(v) > 12 and "@" not in v and p[-1] not in ("file", "id", "k", "f", "host", "store") and "path" not in p and "options" not in p]:
            for cut in (value[:len(value) // 2], value[len(value) // 2:]):
                if attempt(lambda c, p=path, v=cut: put(c, p, v)):
                    break
    return case, count


def shorten(value, path, attempt):
    """Takes out halves, then quarters, and so on."""
    size = len(value)
    while size:
        at = 0
        while True:
            if not attempt(lambda c, p=path, a=at, s=size: get(c, p).__delitem__(slice(a, a + s))):
                at += size
            if at > len(value):
                break
        size //= 2


def strings(case):
    for path, value in list(places(case)):
        for key in value if isinstance(value, dict) else range(len(value)):
            if isinstance(value[key], str):
                yield (*path, key), value[key]


def put(case, path, value):
    get(case, path[:-1])[path[-1]] = value


def replace(case, path, value):
    put(case, path, value)


def only(case, item):
    """Leaves out every other mail, event, task and contact."""
    holds = [f'"id": "{item}"']

    def keep(entries):
        entries[:] = [e for e in entries if holds[0] in json.dumps(e)]
    for account in case.get("accounts", []):
        for folder in account["folders"]:
            keep(folder["mails"])
    for cal in case.get("calendars", []):
        for kind in ("events", "tasks"):
            if kind in cal:
                keep(cal[kind])
    for book in case.get("books", []):
        keep(book["cards"])
        keep(book.setdefault("lists", []))
