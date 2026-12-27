# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Looks for silent loss with made-up profiles. See README.md.

    fuzz.py run      --cli C --validator V --state DIR [--minutes N] [--cases N]
    fuzz.py replay   --cli C --validator V BUNDLE
    fuzz.py selftest --cli C --validator V
    fuzz.py report   --state DIR

Exit code: 0 nothing new, 1 findings that nobody has recorded (or a replay that shows the finding), 2 could not run or did not finish.
"""

import argparse
import datetime
import hashlib
import io
import json
import os
import re
import shutil
import signal
import sqlite3
import sys
import threading
import time
import traceback
import zipfile
from collections import Counter
from concurrent.futures import FIRST_COMPLETED, ThreadPoolExecutor, wait
from pathlib import Path

import gen
import shrink
from pipeline import Case, put, write_json
from tools import LOG_LIMIT, Tools

HERE = Path(__file__).resolve().parent
KNOWN = json.loads((HERE / "known.json").read_text("utf-8"))
SAMPLES = 6                             # distinct causes that are kept for one kind of difference
# A check of this list that never ran in a batch of 100 cases means that the oracle or the generator is broken.
MUST_RUN = ["mail.present", "mail.folder", "mail.subject", "mail.from", "mail.to", "mail.cc", "mail.bcc", "mail.replyto", "mail.sent", "mail.got", "mail.message-id", "mail.references", "mail.importance",
            "mail.text", "mail.html", "mail.shown", "mail.files", "mail.file.bytes", "mail.file.name", "mail.read", "mail.star", "mail.replied", "mail.tags", "mail.original-bytes", "attached.subject",
            "event.present", "event.dates", "event.text", "event.value", "event.reminder", "event.people", "event.zone", "event.own", "task.present", "task.due", "task.done", "contact.name", "contact.value", "contact.email",
            "group.member", "folder.present", "folder.count", "export.bytes", "export.state", "export.tags", "rebuilt.files", "second.mail", "second.own", "third.bytes", "search.terms", "source.unchanged", "damage.mail.present"]


def label(finding):
    """The entry of known.json that this finding belongs to, or None."""
    for entry in KNOWN:
        if (re.search(entry.get("check", ""), finding["check"]) and re.search(entry.get("change", ""), finding["change"])
                and re.search(entry.get("expected", ""), finding["expected"])
                and ("features" not in entry or any(re.search(entry["features"], f) for f in finding["features"]))):
            return entry["id"]
    return None


def fingerprint(finding):
    """Of a finding in a case that was made as small as possible. The same cause gives the same number."""
    return hashlib.sha256("|".join([finding["key"], finding["known"] or "", *finding["features"]]).encode()).hexdigest()[:12]


def judge_case(case, work, tools):
    """The result of one case. A fault of this program is a finding too, never a pass."""
    one = Case(case, work, tools)
    try:
        result = one.run()
    except (KeyError, IndexError, TypeError, ValueError, OSError, AttributeError, StopIteration, sqlite3.Error) as error:
        where = traceback.extract_tb(error.__traceback__)[-1]
        result = {**one.result(), "notRun": {"everything": 1}}
        result["findings"].append({"kind": "harness", "check": f"{Path(where.filename).name}:{where.name}", "change": type(error).__name__, "item": "", "features": [], "expected": "", "actual": traceback.format_exc()[-1500:],
                                   "key": f"harness|{Path(where.filename).name}:{where.name}|{type(error).__name__}"})
    if result["notRun"].get("everything") and not result["findings"]:
        result["findings"].append({"kind": "harness", "check": "case", "change": "not-run", "item": "", "features": [], "expected": "a verdict", "actual": "none", "key": "harness|case|not-run"})
    for finding in result["findings"]:
        if finding["kind"] == "privacy" and case.get("template"):
            finding["features"] = sorted([*finding["features"], "option:template"])
        finding["known"] = label(finding)
    return one, result


def folder_size(path):
    total = 0
    for folder, _, names in os.walk(path):
        for name in names:
            try:
                total += os.path.getsize(os.path.join(folder, name))
            except OSError:
                pass                    # Another case has just removed it.
    return total


# --- Bundles --------------------------------------------------------------------------------------

def bundle(folder, finding, small, original, tools, revision, runs):
    """Everything that is needed to see the finding again, on another computer too."""
    new = folder.with_name(folder.name + ".new")
    shutil.rmtree(new, ignore_errors=True)
    new.mkdir(parents=True)
    work = new / "work"
    one, result = judge_case(small, work, tools)
    write_json(new / "case.json", small)
    write_json(new / "original-case.json", original)
    write_json(new / "finding.json", {**finding, "seed": original["seed"], "family": original["family"], "generator": gen.VERSION, "revision": revision, "shrinkRuns": runs,
                                      "replay": f"python tools/fuzz/{Path(sys.argv[0]).name} replay --cli <converter> --validator <pst-validate> <this folder>",
                                      "found": datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds")})
    write_json(new / "result.json", result)
    if getattr(one, "written", None):
        w = one.written
        write_json(new / "expected.json", {"mails": [{k: str(v) if k == "raw" else v for k, v in m.items() if k != "raw"} for m in w.mails], "events": w.events, "tasks": w.tasks, "contacts": w.contacts,
                                           "groups": w.groups, "searches": w.searches})
    if hasattr(one, "dumped"):
        text = json.dumps(one.dumped[0], ensure_ascii=False, indent=1)
        (new / "actual.json").write_text(text[:2_000_000], "utf-8")
    with zipfile.ZipFile(new / "profile.zip", "w", zipfile.ZIP_DEFLATED) as packed:
        for file in sorted((work / "profile").rglob("*")):
            packed.write(file, file.relative_to(work).as_posix())
    for step in ("convert", "export", "second", "third"):
        for name in ("stdout", "stderr"):
            source = work / step / name
            if source.is_file() and source.stat().st_size:
                (new / f"{step}.{name}.txt").write_bytes(source.read_bytes()[-LOG_LIMIT:])
    for report in (work / "convert").rglob("conversion-report.json"):
        shutil.copyfile(report, new / "conversion-report.json")
    for pst in sorted((work / "convert").rglob("*.pst"))[:1]:
        if pst.stat().st_size < 1 << 20:
            shutil.copyfile(pst, new / "result.pst")
    shutil.rmtree(work, ignore_errors=True)
    sums = [f"{hashlib.sha256(f.read_bytes()).hexdigest()}  {f.name}" for f in sorted(new.iterdir())]
    (new / "SHA256SUMS").write_text("\n".join(sums) + "\n", "utf-8", newline="\n")
    shutil.rmtree(folder, ignore_errors=True)
    new.rename(folder)


def replay(args, tools):
    folder = args.bundle
    finding, case = (json.loads((folder / name).read_text("utf-8")) for name in ("finding.json", "case.json"))
    if case["generator"] != gen.VERSION:
        print(f"The bundle was made by version {case['generator']} of the generator, this is {gen.VERSION}. The case itself is complete, so it is used as it is.")
    work = Path(args.work or folder.parent / (folder.name + ".replay"))
    _, result = judge_case(case, work, tools)
    same = [f for f in result["findings"] if f["key"] == finding["key"]]
    print(json.dumps({"finding": finding["key"], "reproduced": bool(same), "outcome": result["outcome"], "issues": result["issues"], "expected": same[0]["expected"] if same else None,
                      "actual": same[0]["actual"] if same else None, "others": sorted({f["key"] for f in result["findings"]} - {finding["key"]})}, indent=1, ensure_ascii=False))
    if not args.keep:
        shutil.rmtree(work, ignore_errors=True)
    return 2 if result["notRun"].get("everything") and not same else 1 if same else 0


# --- A batch --------------------------------------------------------------------------------------

class Batch:
    def __init__(self, args, tools):
        self.args, self.tools, self.state = args, tools, args.state
        self.state.mkdir(parents=True, exist_ok=True)
        self.build = tools.state()
        self.lock, self.stop = threading.Lock(), threading.Event()
        saved = self.state / "state.json"
        self.memo = json.loads(saved.read_text("utf-8")) if saved.is_file() else {"nextSeed": 1, "cases": 0, "checks": {}, "findings": {}, "labels": {}, "revision": None}
        self.run = {"revision": args.revision, "generator": gen.VERSION, "started": now(), "families": Counter(), "passed": Counter(), "notRun": Counter(), "excused": Counter(), "issues": Counter(),
                    "outcomes": Counter(), "cases": 0, "seconds": 0.0, "peakMemory": 0, "slowest": [0, 0], "new": [], "again": Counter(), "status": "running", "seeds": [], "errors": [], "void": 0}
        self.trying = Counter()

    def room(self):
        """Why no more cases may start, or None."""
        if self.changed():
            return "tools-changed"
        free = shutil.disk_usage(self.state).free
        if free < self.args.reserve_gb * (1 << 30):
            return "disk-reserve"
        if folder_size(self.state) > self.args.limit_mb * (1 << 20):
            return "disk-limit"
        return None

    def changed(self):
        try:
            return self.tools.state() != self.build
        except OSError:
            return True

    def work(self, seed):
        case = gen.make(seed, self.args.family)
        place = self.state / "work" / f"{seed}"
        _, result = judge_case(case, place, self.tools)
        shutil.rmtree(place, ignore_errors=True)
        with self.lock:
            r = self.run
            r["cases"] += 1
            r["families"][case["family"]] += 1
            r["seconds"] += result["seconds"]
            r["outcomes"][result["outcome"] or "none"] += 1
            r["peakMemory"] = max(r["peakMemory"], result["memory"])
            r["slowest"] = max(r["slowest"], [result["seconds"], seed])
            for name in ("passed", "notRun", "excused", "issues"):
                r[name].update(result[name])
        seen = set()
        for finding in result["findings"]:
            if finding["key"] not in seen:
                seen.add(finding["key"])
                self.found(case, finding)

    def found(self, case, finding):
        key, known = finding["key"], finding["known"]
        with self.lock:
            self.run["again"][known or key] += 1
            group = known or key                # one sample is enough for a known one
            samples = self.trying[group]
            have = sum(not f.get("fixedAt") and f["known"] == known and (bool(known) or f["key"] == key) for f in self.memo["findings"].values())
            if self.stop.is_set() or have >= (1 if known else SAMPLES) or samples >= (1 if known else 3):
                return
            self.trying[group] += 1

        place = self.state / "work" / f"shrink-{case['seed']}-{hashlib.sha256(key.encode()).hexdigest()[:6]}"
        last = {}

        def still(candidate):
            if self.stop.is_set():
                return False
            _, result = judge_case(candidate, place, self.tools)
            hit = next((f for f in result["findings"] if f["key"] == key and f["known"] == known), None)
            if hit:
                last.clear()
                last.update(hit)
            return bool(hit)
        if not still(case):
            if self.stop.is_set():
                self.trying[group] -= 1
                shutil.rmtree(place, ignore_errors=True)
                return
            finding = {**finding, "unstable": True}          # It did not come again: a matter of time or order.
            small, runs = case, 1
        else:
            start = case
            if not finding["check"].startswith(("export", "rebuilt", "second", "third")) and still({**case, "oneWay": True}):
                start = {**case, "oneWay": True}             # The way back takes most of the time and has nothing to do with it.
            small, runs = shrink.smaller(start, still, self.args.shrink_minutes, 150, finding["item"])
            still(small)
            finding = dict(last) or finding
        if self.changed():
            self.run["void"] += 1
            shutil.rmtree(place, ignore_errors=True)
            return
        mark = fingerprint(finding)
        with self.lock:
            entry = self.memo["findings"].get(mark)
            if entry:
                entry["times"] += 1
                entry["last"], entry["fixedAt"] = now(), None
                shutil.rmtree(place, ignore_errors=True)
                return
            self.memo["findings"][mark] = {"key": key, "known": known, "features": finding["features"], "first": now(), "last": now(), "times": 1, "seed": case["seed"], "family": case["family"],
                                           "revision": self.args.revision, "expected": finding["expected"], "actual": finding["actual"], "unstable": bool(finding.get("unstable"))}
            self.run["new"].append(mark)
        bundle(self.state / "findings" / mark, finding, small, case, self.tools, self.args.revision, runs)
        shutil.rmtree(place, ignore_errors=True)

    def recheck(self):
        """Looks at every finding again when the build is another one. "fixedAt" means that this build does not show it."""
        if self.memo["revision"] in (None, self.args.revision):
            return
        def one(mark):
            entry, folder = self.memo["findings"][mark], self.state / "findings" / mark
            if self.stop.is_set() or not (folder / "case.json").is_file():
                return
            place = self.state / "work" / f"again-{mark}"
            _, result = judge_case(json.loads((folder / "case.json").read_text("utf-8")), place, self.tools)
            shutil.rmtree(place, ignore_errors=True)
            if result["notRun"].get("everything"):
                return                                       # It says nothing.
            seen = any(f["key"] == entry["key"] for f in result["findings"])
            with self.lock:
                entry["fixedAt"] = None if seen else entry.get("fixedAt") or self.args.revision
        with ThreadPoolExecutor(self.args.jobs) as pool:
            list(pool.map(one, list(self.memo["findings"])))

    def go(self):
        end = time.monotonic() + self.args.minutes * 60
        for name in ("SIGTERM", "SIGINT"):
            signal.signal(getattr(signal, name), lambda *_: self.stop.set())
        shutil.rmtree(self.state / "work", ignore_errors=True)
        self.recheck()
        why = None
        with ThreadPoolExecutor(self.args.jobs) as pool:
            running, started = set(), 0
            while True:
                while len(running) < self.args.jobs and not why:
                    why = ("stopped" if self.stop.is_set() else "time" if time.monotonic() > end else "cases" if self.args.cases and started >= self.args.cases else self.room() if started % 10 == 0 else None)
                    if why:
                        break
                    seed = self.memo["nextSeed"] if self.args.seed is None else self.args.seed + started
                    if self.args.seed is None:
                        self.memo["nextSeed"] += 1
                    started += 1
                    self.run["seeds"] = [self.run["seeds"][0] if self.run["seeds"] else seed, seed]
                    running.add(pool.submit(self.work, seed))
                if not running:
                    break
                done, running = wait(running, timeout=5, return_when=FIRST_COMPLETED)
                for future in done:
                    if error := future.exception():         # A fault of this program. The run proves nothing then.
                        self.run["errors"].append("".join(traceback.format_exception(error))[-3000:])
                        why = "own-fault"
                if done:
                    self.save("running")
        shutil.rmtree(self.state / "work", ignore_errors=True)
        if self.changed():
            why = "tools-changed"
        self.run["ended"], self.run["endedBy"] = now(), why
        gaps = [name for name in MUST_RUN if not self.run["passed"][name]] if self.run["cases"] >= 100 and not self.args.family else []
        self.run["gaps"] = gaps
        unknown = any(not e["known"] and not e.get("fixedAt") for e in self.memo["findings"].values())
        bad = why not in ("time", "cases") or gaps or not self.run["cases"]
        self.save("incomplete" if bad else "findings" if unknown else "clean")
        return 2 if bad else 1 if self.run["new"] and any(not self.memo["findings"][m]["known"] for m in self.run["new"]) else 0

    def save(self, status):
        with self.lock:
            self.run["status"], self.run["saved"] = status, now()
            if status != "running":
                self.memo["cases"] += self.run["cases"]
                total = Counter(self.memo["checks"])
                total.update(self.run["passed"])
                self.memo["checks"], self.memo["revision"] = dict(total), self.args.revision
                (self.state / "runs").mkdir(exist_ok=True)
                write_json(self.state / "runs" / (self.run["started"].replace(":", "").replace("-", "")[:15] + ".json"), self.run)
                for old in sorted((self.state / "runs").glob("*.json"))[:-200]:
                    old.unlink()
            write_json(self.state / "state.json", self.memo)
            write_summary(self.state, self.memo, self.run)


def now():
    return datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds")


def write_summary(state, memo, run):
    """summary.json for programs, summary.md for people."""
    findings = memo["findings"]
    summary = {"schemaVersion": 1, "status": run["status"], "revision": run["revision"], "saved": run["saved"], "lastRun": {k: v for k, v in run.items() if k not in ("passed", "issues")},
               "checksInLastRun": sum(run["passed"].values()), "casesEver": memo["cases"] + (run["cases"] if run["status"] == "running" else 0),
               "checksEver": sum(memo["checks"].values()) + (sum(run["passed"].values()) if run["status"] == "running" else 0), "nextSeed": memo["nextSeed"],
               "freeDiskGB": round(shutil.disk_usage(state).free / (1 << 30), 1), "stateMB": round(folder_size(state) / (1 << 20), 1), "findings": findings}
    write_json(state / "summary.json", summary)
    out = io.StringIO()
    notes = {k["id"]: k for k in KNOWN}
    print(f"# Fuzzer: {run['status']}\n", file=out)
    print(f"Revision {run['revision']}, generator {gen.VERSION}. Saved {run['saved']}. A date that is older than a day means that the service does not run.\n", file=out)
    print("| | Last run | Ever |\n| --- | --- | --- |", file=out)
    print(f"| Cases | {run['cases']} | {summary['casesEver']} |\n| Checks passed | {summary['checksInLastRun']} | {summary['checksEver']} |", file=out)
    print(f"| Not run | {sum(run['notRun'].values())} | |\n| Difference that the report names | {sum(run['excused'].values())} | |\n| Most memory | {run['peakMemory'] >> 20} MB | |", file=out)
    print(f"\nEnded by: {run.get('endedBy')}. Free disk: {summary['freeDiskGB']} GB. Here: {summary['stateMB']} MB.", file=out)
    if run["errors"]:
        print("\n**The fuzzer itself failed:**\n\n```\n" + run["errors"][0] + "```", file=out)
    if run.get("gaps"):
        print("\n**Checks that never ran, so this run proves nothing about them:** " + ", ".join(run["gaps"]), file=out)
    fixed = [m for m in findings if findings[m].get("fixedAt")]
    for title, chosen in (("New and unexplained", [m for m in findings if not findings[m]["known"] and m not in fixed]), ("Known", [m for m in findings if findings[m]["known"] and m not in fixed]),
                          ("Not seen any more in a later build", fixed)):
        print(f"\n## {title}: {len(chosen)}\n", file=out)
        for mark in sorted(chosen, key=lambda m: findings[m]["key"]):
            f = findings[mark]
            print(f"- `{mark}` {f['key'].replace('|', ' / ')} ({', '.join(f['features']) or 'no features'}). Seed {f['seed']} {f['family']}, first {f['first'][:16]} at {f['revision']}"
                  + (f". {f['known']}: {notes[f['known']]['note']}" if f["known"] in notes else "") + (". Did not come again" if f["unstable"] else "") + (f". Gone at {f['fixedAt']}" if f.get("fixedAt") else ""), file=out)
            if not f["known"]:
                print(f"  - expected `{plain(f['expected'])}`\n  - found `{plain(f['actual'])}`", file=out)
    text = out.getvalue()
    (state / "summary.md.new").write_text(text, "utf-8", newline="\n")
    put(state / "summary.md.new", state / "summary.md")
    return text


def plain(text):
    return re.sub(r"[`\r\n]+", " ", text)[:300]


def main(argv=None):
    options = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = options.add_subparsers(dest="command", required=True)
    for name in ("run", "replay", "selftest", "report"):
        c = commands.add_parser(name)
        if name != "report":
            c.add_argument("--cli", required=True)
            c.add_argument("--validator", required=True)
            c.add_argument("--timeout", type=int, default=180, help="seconds for one run of a tool")
        if name in ("run", "report"):
            c.add_argument("--state", type=Path, required=True)
        if name == "run":
            c.add_argument("--minutes", type=float, default=20)
            c.add_argument("--cases", type=int, default=0)
            c.add_argument("--jobs", type=int, default=2)
            c.add_argument("--family", choices=list(gen.FAMILIES))
            c.add_argument("--seed", type=int, help="begin here instead of after the last run")
            c.add_argument("--revision", default="unknown")
            c.add_argument("--limit-mb", type=int, default=1500, help="for the whole state folder")
            c.add_argument("--reserve-gb", type=float, default=5, help="free space that must stay")
            c.add_argument("--shrink-minutes", type=float, default=2)
        if name == "replay":
            c.add_argument("bundle", type=Path)
            c.add_argument("--work", help="folder for the run")
            c.add_argument("--keep", action="store_true", help="leave the files of the run")
        if name == "selftest":
            c.add_argument("--work", type=Path, required=True)
    args = options.parse_args(argv)
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    if args.command == "report":
        print((args.state / "summary.md").read_text("utf-8"))
        return 0
    try:
        tools = Tools(args.cli, args.validator, args.timeout)
    except FileNotFoundError as error:
        print(f"Cannot start: {error}", file=sys.stderr)
        return 2
    if args.command == "replay":
        return replay(args, tools)
    if args.command == "selftest":
        import selftest
        return selftest.main(tools, args.work)
    batch = Batch(args, tools)
    try:
        return batch.go()
    except Exception:                                       # noqa: BLE001 - exit code 1 would mean "findings"
        traceback.print_exc()
        batch.run["errors"].append(traceback.format_exc()[-3000:])
        batch.run["endedBy"] = "own-fault"
        batch.save("incomplete")
        return 2


if __name__ == "__main__":
    os.environ.setdefault("PYTHONUTF8", "1")
    sys.exit(main())
