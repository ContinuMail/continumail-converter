# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""No command may change the profile of Thunderbird, also not one that is stopped, and none may leave a copy of it behind.

It also puts the databases of a case into the states that a running or a crashed Thunderbird leaves them in."""

import contextlib
import ctypes
import hashlib
import json
import os
import random
import re
import sqlite3

OURS = "m2p-*"                  # what the converter calls its folders for temporary files
STATES = ["wal", "wal-rows", "wal-shm", "journal", "journal-old"]


def tree(root):
    """Every file and folder of the source, with its content and time of change. SQLite may write in a -shm file, which holds no data, but may not make or delete one."""
    found = {}
    for path in sorted(root.rglob("*")):
        name = str(path.relative_to(root)).replace("\\", "/")
        found[name] = "folder" if path.is_dir() else "shared memory" if name.endswith("-shm") else (hashlib.sha256(path.read_bytes()).hexdigest(), path.stat().st_mtime_ns)
    return found


@contextlib.contextmanager
def watch(judge, profile, work, name, killed=False):
    """Around one command: the source is the same after it, and its folder for temporary files has nothing of ours."""
    before = tree(profile)
    yield
    after = tree(profile)
    changed = sorted(k for k in before.keys() | after.keys() if before.get(k) != after.get(k))
    judge.same("source.unchanged", [], changed, {}, change="changed" if name == "convert" else f"changed-by-{name}", kind="source-changed")
    if killed:
        judge.not_run["temp.left"] += 1          # A program that was killed cannot clean up.
    else:
        judge.same("temp.left", [], sorted(re.sub(r"[0-9a-f]{32}", "#", p.name) for p in (work / "temp").glob(OURS)), {}, change=f"left-by-{name}", kind="source-changed")


@contextlib.contextmanager
def held(path):
    """As when a backup program or missing rights keep everybody else out."""
    if os.name == "nt":
        kernel = ctypes.windll.kernel32
        kernel.CreateFileW.restype, kernel.CloseHandle.argtypes = ctypes.c_void_p, [ctypes.c_void_p]
        handle = kernel.CreateFileW(str(path), 0x80000000, 0, None, 3, 0, None)       # reading, shared with nobody
        if handle in (None, ctypes.c_void_p(-1).value):
            raise OSError(f"{path.name} could not be held")
        try:
            yield
        finally:
            kernel.CloseHandle(handle)
    else:
        mode = path.stat().st_mode
        path.chmod(0)
        try:
            if os.access(path, os.R_OK):
                raise OSError("this user can read everything, so nothing can be held")
            yield
        finally:
            path.chmod(mode)


def fault(text):
    """The exception in a text of the converter about one mail, or None. Such a mail is lost to a fault of ours, whatever the report calls it."""
    found = re.search(r"could not be converted \((\w+)\)", text or "")
    return found and found[1]


def others(case, programs, judge, profile, work, seconds):
    """discover, scan, and a conversion that is stopped somewhere on its way."""
    with watch(judge, profile, work / "discover", "discover"):
        run = programs.discover(work / "discover", profile)
    try:
        sources = json.loads(run.stdout)["sources"] if ended(judge, run, "discover", (0,)) else []
    except (ValueError, KeyError):
        judge.find("report", "discover.output", "unreadable", actual=run.stdout)
        sources = []
    boxes = [s["path"] for s in sources if s["type"] == "mbox"]
    if boxes:
        with watch(judge, profile, work / "scan", "scan"):
            run = programs.scan(work / "scan", boxes)
        if ended(judge, run, "scan", (0,)):
            for one in json.loads(run.stdout)["skipped"]:
                if name := fault(one.get("reason")):
                    judge.find("crash", "scan.mail", name, expected="a mail", actual=one["reason"])
            judge.passed["scan.mail"] += 1
    rng = random.Random(f"stop/{case.get('seed')}")
    how, after = rng.choice(["cancel", "cancel", "kill"]), rng.uniform(0.2, 1.0) * seconds
    with watch(judge, profile, work / "stopped", "stopped", how == "kill"):
        run, _, psts = programs.convert(work / "stopped", profile, stop=(how, after))
    if how == "cancel" and ended(judge, run, "stopped", (0, 2, 3, 4)):
        said = {p.replace("\\", "/") for p in run.final.get("outputs") or []}
        loose = [p.name for p in psts if str(p).replace("\\", "/") not in said and not any("partial" in part for part in p.relative_to(work).parts[:-1])]
        judge.same("stopped.outputs", [], loose, {}, change="not-named", kind="report")


def ended(judge, run, name, codes):
    text = run.stderr + str(run.final.get("message", ""))
    shape = re.search(r"\b(\w+Exception)\b", text)
    if run.timed_out:
        judge.find("hang", name, "timeout", expected="an end", actual="stopped after the time limit")
    elif run.code not in codes or shape:
        judge.find("crash", name, shape[1] if shape else f"exit-{run.code}", expected="a result", actual=f"exit {run.code}: {text}")
    else:
        judge.passed[name] += 1
        return True
    return False


# --- Databases that are in use --------------------------------------------------------------------

def _rows(db):
    """{table: (columns, rows)}, with the number of each row where it has no key of its own."""
    found = {}
    for (table,) in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'").fetchall():
        columns = [c[1] for c in db.execute(f"PRAGMA table_info({table})")]
        found[table] = columns, db.execute(f"SELECT {','.join(columns)} FROM {table} ORDER BY rowid").fetchall()
    return found


def leave(path, state):
    """The same rows as before, but not all in the file itself. A program that reads only this file misses them."""
    beside = lambda end: path.with_name(path.name + end)
    db = sqlite3.connect(path, isolation_level=None)
    try:
        rows = _rows(db)
        saved = {}

        def keep(*ends):
            for end in ends:
                with contextlib.suppress(OSError):         # Windows does not let anybody read a locked -shm
                    saved[beside(end)] = beside(end).read_bytes()
        if state.startswith("wal"):
            db.execute("PRAGMA journal_mode=WAL").fetchall()
            if state != "wal":
                db.execute("PRAGMA wal_autocheckpoint=0").fetchall()
                for table in rows:
                    db.execute(f"DELETE FROM {table}")
                db.execute("PRAGMA wal_checkpoint(TRUNCATE)").fetchall()
                db.execute("BEGIN")
                for table, (columns, values) in rows.items():
                    db.executemany(f"INSERT INTO {table} ({','.join(columns)}) VALUES ({','.join('?' * len(columns))})", values)
                db.execute("COMMIT")
                keep("", "-wal", *(["-shm"] if state == "wal-shm" else []))
        elif state == "journal":                           # in the middle of a change that must be undone
            db.execute("PRAGMA journal_mode=DELETE").fetchall()
            db.execute("PRAGMA cache_size=1").fetchall()
            db.execute("BEGIN IMMEDIATE")
            for table in rows:
                db.execute(f"DELETE FROM {table}")
            db.execute("CREATE TABLE half_done (data)")
            for _ in range(60):                            # more than fits in memory, so it is on the disk already
                db.execute("INSERT INTO half_done VALUES (zeroblob(4000))")
            keep("", "-journal")
            db.execute("ROLLBACK")
        else:                                              # an old one that means nothing
            db.execute("PRAGMA journal_mode=PERSIST").fetchall()
            db.execute("BEGIN IMMEDIATE")
            db.execute("CREATE TABLE half_done (data)")
            db.execute("DROP TABLE half_done")
            db.execute("COMMIT")
    finally:
        db.close()
    for file, data in saved.items():
        file.write_bytes(data)
