#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Runs the targets of tools/Mail2Pst.Fuzz one after the other with libFuzzer, and keeps each finding once.

runner.py run --build DIR --state DIR --minutes N [--slice SECONDS] [--targets a,b]
runner.py prove --build DIR --work DIR        the counters must lead the search, and a fault that is always there must be found, or the build is no use

The build has "plain" (to repeat a finding), "instrumented" (to search) and "libfuzzer-dotnet".
Exit: 0 nothing new, 1 new findings, 2 the run proves nothing.
"""
import argparse, collections, hashlib, json, os, pathlib, random, re, shutil, signal, subprocess, sys, time

EXE = "Mail2Pst.Core.Tests"
HEAP = "0x50000000"                      # 1.25 GB: .NET says when it is too much. libFuzzer sees only its own memory, not that of .NET.
MOST_CORPUS = 3000                       # files for each target, before the corpus is made smaller
# Slow targets have more to find for each minute, so they get more than one turn in a round.
TURNS = collections.Counter({"pst": 3, "clean": 3, "roundtrip": 2, "mail": 2, "calendar-db": 2, "contacts-db": 2})


def environment(tmp, known=None):
    env = {k: v for k, v in os.environ.items() if k in ("PATH", "HOME", "LANG", "TZ") or k.startswith("MAIL2PST_")}
    env.update(TMPDIR=str(tmp), DOTNET_GCHeapHardLimit=HEAP, DOTNET_gcServer="0", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_EnableDiagnostics="0")
    if known:
        env["MAIL2PST_FUZZ_KNOWN"] = str(known)
    return env


def call(command, env, cwd, seconds):
    """Runs it in its own group, and leaves nothing of it running: libFuzzer does not stop its .NET process after a timeout."""
    process = subprocess.Popen([str(c) for c in command], env=env, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, start_new_session=True)
    try:
        out = process.communicate(timeout=seconds)[0]
        code = process.returncode
    except subprocess.TimeoutExpired:
        os.killpg(process.pid, signal.SIGKILL)
        out, code = process.communicate()[0], None
    try:
        os.killpg(process.pid, signal.SIGKILL)
    except ProcessLookupError:
        pass
    if "libfuzzer" in str(command[0]):      # it leaves its shared memory behind when it stops at a finding
        subprocess.run(["ipcrm", "--all=shm"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    return code, out.decode("utf-8", "replace")


def empty(folder):
    shutil.rmtree(folder, ignore_errors=True)
    folder.mkdir(parents=True)
    return folder


def write(path, text):
    new = path.with_name(path.name + ".new")
    new.write_text(text, encoding="utf-8")
    os.replace(new, path)


class Runner:
    def __init__(self, build, state, tmp):
        self.plain, self.tested, self.driver = build / "plain" / EXE, build / "instrumented" / EXE, build / "libfuzzer-dotnet"
        self.dict = build / "dict"
        self.revision = (build / "revision").read_text().strip() if (build / "revision").exists() else "?"
        self.state, self.tmp = state, tmp
        self.known = state / "known.txt"
        self.file = state / "state.json"
        self.data = json.loads(self.file.read_text()) if self.file.exists() else {"turn": 0, "targets": {}, "revision": None}
        for name in ("corpus", "findings"):
            (state / name).mkdir(parents=True, exist_ok=True)

    def save(self):
        write(self.file, json.dumps(self.data, indent=1, sort_keys=True))
        self.summary()

    # ---- findings --------------------------------------------------------------------------------------------

    def open_findings(self):
        found = []
        for file in sorted((self.state / "findings").glob("*/finding.json")):
            finding = json.loads(file.read_text())
            if finding["state"] == "open":
                found.append((file, finding))
        return found

    def write_known(self):
        write(self.known, "".join(f["signature"] + "\n" for _, f in self.open_findings()))

    def name(self, target, file):
        """What the plain build says of an input. None when it shows nothing."""
        code, out = call([self.plain, "signature", target, file], environment(empty(self.tmp)), self.tmp, 150)
        if code == 0:
            return None, out
        if code == 1:
            line = next((l for l in out.splitlines() if l.startswith(target + " ")), None)
            if line:
                return line.strip(), out
        # The process itself ended: no stack left, no memory left, or a loop without an end.
        kind = "hang" if code is None or "HANG " in out else "stack" if "Stack overflow" in out or "StackOverflow" in out else "memory" if "Out of memory" in out or "OutOfMemory" in out else f"ended-{code}"
        place = re.search(r"at ((?:Mail2Pst\.Core|PSTFileFormat)\.[\w.`<>]+)", out)
        return f"{target} process {kind}" + (f" {place.group(1)}" if place and kind == "stack" else ""), out

    def keep(self, target, file):
        """Files a finding under its name. True when it is new."""
        signature, out = self.name(target, file)
        if signature is None:
            signature, out = f"{target} not-repeated", "The plain build shows nothing for this input.\n" + out
        slug = re.sub(r"[^A-Za-z0-9.-]+", "_", signature)[:90] + "-" + hashlib.sha256(signature.encode()).hexdigest()[:8]
        folder = self.state / "findings" / slug
        record = folder / "finding.json"
        if record.exists():
            finding = json.loads(record.read_text())
            back = finding["state"] != "open"
            finding.update(times=finding["times"] + 1, last=self.revision, state="open")
            write(record, json.dumps(finding, indent=1))
            self.write_known()
            if back:                        # the old input is the one that was fixed, and says nothing any more
                self.inputs(folder, signature, target, file, out)
            return back
        folder.mkdir(parents=True, exist_ok=True)
        self.inputs(folder, signature, target, file, out)
        write(record, json.dumps({"signature": signature, "target": target, "state": "open", "times": 1, "first": self.revision, "last": self.revision, "when": int(time.time())}, indent=1))
        self.write_known()
        print(f"NEW {signature}", flush=True)
        return True

    def inputs(self, folder, signature, target, file, out):
        shutil.copyfile(file, folder / "input.bin")
        small = self.tmp.parent / "small.bin"
        small.unlink(missing_ok=True)
        if " process " not in signature and "not-repeated" not in signature:
            call([self.plain, "shrink", target, file, small], environment(empty(self.tmp)), self.tmp, 200)
        shutil.copyfile(small if small.exists() else file, folder / "smallest.bin")
        (folder / "error.txt").write_text(out[-20000:], encoding="utf-8")

    def recheck(self):
        """With another build: what no longer shows is fixed, and is looked for again."""
        if self.data["revision"] == self.revision:
            return
        for file, finding in self.open_findings():
            if "not-repeated" in finding["signature"]:
                finding["state"] = "closed"
            elif self.name(finding["target"], file.parent / "smallest.bin")[0] != finding["signature"]:
                finding.update(state="fixed", last=self.revision)
            write(file, json.dumps(finding, indent=1))
        self.data["revision"] = self.revision
        self.write_known()
        self.save()

    # ---- the search ------------------------------------------------------------------------------------------

    def turn(self, target, seconds):
        stats = self.data["targets"].setdefault(target, {"runs": 0, "seconds": 0, "features": 0, "corpus": 0, "stops": 0})
        corpus = self.state / "corpus" / target
        corpus.mkdir(exist_ok=True)
        if not any(corpus.iterdir()):
            call([self.plain, "seeds", target, corpus], environment(empty(self.tmp)), self.tmp, 60)
        self.reduce(target, corpus)
        new, end = 0, time.monotonic() + seconds
        while (left := int(end - time.monotonic())) > 15:
            crashes = empty(self.tmp.parent / "crashes")
            command = [self.driver, f"--target_path={self.tested}", f"--target_arg={target}", f"-max_total_time={left}", "-timeout=90", "-rss_limit_mb=0", "-print_final_stats=1",
                       "-max_len=" + ("4096" if target in ("mail", "mbox", "vcard", "meeting", "mork", "msf") else "1024"), f"-artifact_prefix={crashes}/", "-reload=0"]
            if (self.dict / f"{target}.dict").exists():
                command.append(f"-dict={self.dict / (target + '.dict')}")
            began = time.monotonic()
            code, out = call(command + [corpus], environment(empty(self.tmp), self.known), self.tmp, left + 150)
            took = time.monotonic() - began
            ran = [int(n) for n in re.findall(r"stat::number_of_executed_units:\s*(\d+)", out)] or [int(n) for n in re.findall(r"^#(\d+)\t", out, re.M)][-1:]
            features = [int(n) for n in re.findall(r"\bft: (\d+)", out)]
            stats["runs"] += sum(ran)
            stats["seconds"] += int(took)
            stats["features"] = max([stats["features"] if stats.get("revision") == self.revision else 0] + features)
            stats["revision"] = self.revision
            files = sorted(crashes.iterdir())
            if not files and code == 0:
                break
            stats["stops"] += 1
            if not files:
                raise RuntimeError(f"{target}: the driver ended with {code} and saved no input:\n{out[-3000:]}")
            new += sum(self.keep(target, file) for file in files)
        stats["corpus"] = sum(1 for _ in corpus.iterdir())
        self.save()
        return new

    def reduce(self, target, corpus):
        files = list(corpus.iterdir())
        if len(files) <= MOST_CORPUS and sum(f.stat().st_size for f in files) < 30 << 20:
            return
        less = empty(corpus.with_name(target + ".less"))
        code, _ = call([self.driver, f"--target_path={self.tested}", f"--target_arg={target}", "-merge=1", "-timeout=90", "-rss_limit_mb=0", f"-artifact_prefix={empty(self.tmp.parent / 'crashes')}/", less, corpus],
                       environment(empty(self.tmp), self.known), self.tmp, 900)
        kept = sum(1 for _ in less.iterdir())
        if code != 0 or not 0 < kept < len(files) or kept > MOST_CORPUS:       # by chance then
            empty(less)
            for file in random.sample(files, MOST_CORPUS // 2):
                shutil.copyfile(file, less / file.name)
        shutil.rmtree(corpus)
        less.rename(corpus)

    def summary(self):
        lines = [f"# Targets with libFuzzer, build {self.revision}", "", "| target | runs | hours | features | corpus | stops |", "| --- | --- | --- | --- | --- | --- |"]
        for target, s in sorted(self.data["targets"].items()):
            lines.append(f"| {target} | {s['runs']} | {s['seconds'] / 3600:.1f} | {s['features']} | {s['corpus']} | {s['stops']} |")
        findings = [json.loads(f.read_text()) for f in sorted((self.state / "findings").glob("*/finding.json"))]
        lines += ["", f"{sum(f['state'] == 'open' for f in findings)} open findings, {sum(f['state'] != 'open' for f in findings)} closed.", ""]
        lines += [f"- {f['state']}: `{f['signature']}` ({f['times']} times, first in {f['first']})" for f in findings]
        write(self.state / "summary.md", "\n".join(lines) + "\n")


# "planted" fails for an index with a row in a table. No seed has one.
ROW = b'// <!-- <mdb:mork:z v="1.4"/> -->\n< <(a=c)>(80=a)(81=b)>\n{1:^80 {(k^81:c)} [1:^80(^81=b)] }\n'


def prove(runner):
    """Whether a quiet run says anything. It does not wait for luck: a search may miss the fault for minutes."""
    stats = lambda: runner.data["targets"]["planted"]
    tested, runner.tested = runner.tested, runner.plain
    runner.turn("planted", 20)
    blind = stats()["features"]
    runner.tested = tested
    runner.turn("planted", 60)
    seen = stats()["features"]
    print(f"Paths seen without the counters: {blind}, with them: {seen}.")
    if blind > 50 or seen < 500:
        print("The counters in the code do not lead the search.", file=sys.stderr)
        return 2
    (runner.state / "corpus" / "planted" / "row").write_bytes(ROW)
    runner.turn("planted", 20)
    if not any(f["signature"] == "planted planted" for _, f in runner.open_findings()):
        print("The planted fault was not found.", file=sys.stderr)
        return 2
    print("The planted fault was found.")
    return 0


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("what", choices=["run", "prove"])
    parser.add_argument("--build", type=pathlib.Path, required=True)
    parser.add_argument("--state", "--work", type=pathlib.Path, required=True)
    parser.add_argument("--tmp", type=pathlib.Path, help="a folder for the files of one input, best in memory")
    parser.add_argument("--minutes", type=float, default=50)
    parser.add_argument("--slice", type=int, default=240)
    parser.add_argument("--targets")
    parser.add_argument("--reserve-gb", type=float, default=5)
    options = parser.parse_args()
    options.state.mkdir(parents=True, exist_ok=True)
    runner = Runner(options.build.resolve(), options.state.resolve(), (options.tmp or options.state / "tmp").resolve() / "work")

    if options.what == "prove":
        return prove(runner)

    runner.recheck()
    names = [t for t in subprocess.run([runner.plain, "targets"], capture_output=True, text=True, check=True).stdout.split() if t != "planted"]
    if options.targets:
        names = options.targets.split(",")
    order = [name for turn in range(3) for name in names if max(1, TURNS[name]) > turn]
    new, end = 0, time.monotonic() + options.minutes * 60
    while time.monotonic() < end - 30:
        if shutil.disk_usage(options.state).free < options.reserve_gb * (1 << 30):
            print("Too little disk space is free.", file=sys.stderr)
            return 2
        target = order[runner.data["turn"] % len(order)]
        runner.data["turn"] += 1
        new += runner.turn(target, min(options.slice, end - time.monotonic()))
    return 1 if new else 0


if __name__ == "__main__":
    sys.exit(main())
