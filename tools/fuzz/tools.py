# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Runs the converter and the independent PST reader, with limits on time, memory and output."""

import contextlib
import ctypes
import hashlib
import json
import os
import signal
import subprocess
import sys
import threading
import time
from pathlib import Path

LOG_LIMIT = 64 * 1024
ZONE = "Europe/Copenhagen"      # of both the converter and this program, where the system lets us choose (not on Windows)
if hasattr(time, "tzset"):              # The expected values are made in the same zone as the converter runs in.
    os.environ["TZ"] = ZONE
    time.tzset()


class Result:
    def __init__(self, code, stdout, stderr, memory, timed_out):
        self.code, self.stdout, self.stderr, self.memory, self.timed_out = code, stdout, stderr, memory, timed_out
        self.events = []
        for line in stdout.splitlines():
            try:
                event = json.loads(line)
            except ValueError:
                continue
            if isinstance(event, dict):
                self.events.append(event)

    @property
    def final(self):
        return self.events[-1] if self.events else {}


def command(path):
    path = Path(path).resolve()
    if not path.is_file():
        raise FileNotFoundError(f"tool not found: {path}")
    return {".py": [sys.executable], ".dll": ["dotnet"]}.get(path.suffix.lower(), []) + [str(path)]


def _windows_peak(process):
    class Counters(ctypes.Structure):
        _fields_ = [("cb", ctypes.c_uint32), ("faults", ctypes.c_uint32)] + [
            (name, ctypes.c_size_t) for name in ("peak", "now", "a", "b", "c", "d", "e", "f")]
    counters = Counters(cb=ctypes.sizeof(Counters))
    query = ctypes.windll.psapi.GetProcessMemoryInfo
    query.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32]
    return counters.peak if query(int(process._handle), ctypes.byref(counters), counters.cb) else None


def execute(arguments, work, timeout=180, stop=None):
    """The output goes to files in `work`, which is also the folder for temporary files. `stop` is ("cancel" or "kill", seconds)."""
    temp = work / "temp"
    temp.mkdir(parents=True, exist_ok=True)
    environment = dict(os.environ, TEMP=str(temp), TMP=str(temp), TMPDIR=str(temp), TZ=ZONE, DOTNET_CLI_TELEMETRY_OPTOUT="1")
    out_path, err_path = work / "stdout", work / "stderr"
    late = threading.Event()
    with open(out_path, "wb") as out, open(err_path, "wb") as err:
        process = subprocess.Popen(arguments, stdin=subprocess.PIPE if stop else subprocess.DEVNULL, stdout=out, stderr=err, env=environment)

        def kill():
            if os.name == "nt":
                process.kill()
            elif process.returncode is None:
                with contextlib.suppress(ProcessLookupError):       # Popen.kill() would take the status that wait4 needs
                    os.kill(process.pid, signal.SIGKILL)

        def too_late():
            late.set()
            kill()

        def cancel():
            with contextlib.suppress(OSError):          # it has ended already
                process.stdin.write(b"cancel\n")
                process.stdin.flush()
        killers = [threading.Timer(timeout, too_late)]
        if stop:
            killers.append(threading.Timer(stop[1], kill if stop[0] == "kill" else cancel))
        for killer in killers:
            killer.start()
        try:
            if os.name == "nt":
                code = process.wait()
                memory = _windows_peak(process)
            else:
                _, status, usage = os.wait4(process.pid, 0)
                code = process.returncode = os.waitstatus_to_exitcode(status)
                memory = usage.ru_maxrss * 1024
        finally:
            for killer in killers:
                killer.cancel()
            with contextlib.suppress(OSError):
                if stop:
                    process.stdin.close()
    return Result(code, out_path.read_bytes().decode("utf-8", "replace"), err_path.read_bytes()[-LOG_LIMIT:].decode("utf-8", "replace"), memory, late.is_set())


class Tools:
    def __init__(self, cli, validator, timeout=180):
        self.cli, self.validator, self.timeout = command(cli), command(validator), timeout
        self.more = {}                          # more options for a command: {"convert": [...], "export": [...]}
        self.files = {Path(cli).resolve().parent, Path(validator).resolve()}

    def state(self):
        """A digest of the programs. A build that loses or changes a file during a run makes findings that are not true."""
        every = [f for top in self.files for f in ([top] if top.is_file() else top.rglob("*")) if f.is_file()]
        total = hashlib.sha256()
        for file in sorted(every):
            total.update(f"{file}|".encode() + hashlib.sha256(file.read_bytes()).digest())
        return total.hexdigest()

    def discover(self, work, profile):
        work.mkdir(parents=True)
        return execute([*self.cli, "discover", "--input", str(profile)], work, self.timeout)

    def scan(self, work, boxes):
        work.mkdir(parents=True)
        (work / "list.txt").write_text("\n".join(boxes), "utf-8")
        return execute([*self.cli, "scan", "--input-list", str(work / "list.txt")], work, self.timeout)

    def convert(self, work, profile=None, config=None, stop=None):
        """(result, report, [pst files])"""
        work.mkdir(parents=True)
        arguments = ["convert"]
        if profile:
            arguments += ["--profile", str(profile)]
        if config:
            (work / "config.json").write_text(json.dumps(config, ensure_ascii=False), "utf-8")
            arguments += ["--config", str(work / "config.json")]
        run = execute([*self.cli, *arguments, *self.more.get("convert", []), "--output", str(work / "out")], work, self.timeout, stop)
        report, path = None, run.final.get("report")
        if isinstance(path, str) and os.path.isfile(path):
            try:
                report = json.loads(Path(path).read_text("utf-8-sig"))
            except ValueError:
                report = None
        # An incomplete run leaves its PST in a "partial" folder. It is judged all the same.
        return run, report, sorted(p for p in work.rglob("*.pst") if "temp" not in p.relative_to(work).parts[:1])

    def dump(self, pst, work):
        """(every value in the PST, the folder list) by the independent reader. None when it cannot read the file."""
        work.mkdir(parents=True, exist_ok=True)
        found = []
        for option in (["--dump-raw"], []):
            run = execute([*self.validator, *option, str(pst)], work, self.timeout)
            try:
                found.append(json.loads(run.stdout))
            except ValueError:
                found.append(None)
        return found

    def export(self, pst, work):
        """(result, folder of the exported profile or None)"""
        work.mkdir(parents=True)
        run = execute([*self.cli, "export", "--input", str(pst), "--output", str(work / "out"), *self.more.get("export", [])], work, self.timeout)
        places = [p for p in (work / "out", *work.glob("out.partial-*/out")) if p.is_dir()]
        return run, next(iter(places), None)
