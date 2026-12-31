# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""The tests run in parts on GitHub. This checks that the parts together are the whole list, with each test once,
and that no test project of the solution is left out.
python .github/test-parts.py <folder>     the folder holds <project>.list (dotnet test --list-tests) and the .trx files of the parts"""
import collections, pathlib, re, sys, xml.etree.ElementTree as xml

SPACE = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
ROOT = pathlib.Path(__file__).resolve().parent.parent
PROJECTS = "Mail2Pst.Core.Tests", "Mail2Pst.Integration.Tests", "Mail2Pst.Property.Tests"


def in_solution():
    """The test projects of the solution: each that uses Microsoft.NET.Test.Sdk or calls itself a test project, whatever its name."""
    solution, tests = ROOT / "Mail2Pst.sln", set()
    if not solution.is_file():
        raise SystemExit(f"{solution} is missing, so nobody knows which test projects there are.")
    for path in re.findall(r'^Project\(.*?\) = ".*?", "(.*?\.\w*proj)"', solution.read_text("utf-8-sig"), re.MULTILINE):
        file = ROOT / path.replace("\\", "/")
        if not file.is_file():
            raise SystemExit(f"{path} is in the solution, but there is no such file.")
        for item in xml.parse(file).getroot().iter():
            tag, package = item.tag.rpartition("}")[2], (item.get("Include") or "").strip().lower()
            if tag == "PackageReference" and package == "microsoft.net.test.sdk" or tag == "IsTestProject" and (item.text or "").strip().lower() == "true":
                tests.add(file.stem)
    if not tests:
        raise SystemExit("No test project was found in the solution.")
    return tests


def plain(name):
    """The name without the letters that the list and the result file write in different ways. How often a name comes still counts."""
    return re.sub(r"\\u[0-9a-fA-F]{4}|[^\x20-\x7e]|\?", "", name).strip()


def listed(path):
    """The names that the test program itself gives: the indented lines."""
    lines = path.read_bytes().decode("utf-8", "replace").split("\n")
    return collections.Counter(plain(line) for line in lines if line.startswith("    "))


def ran(path):
    """Project, names and number of skipped tests of one result file. A test case with rows made at run time counts once, as in the list."""
    root, names, projects = xml.parse(path).getroot(), collections.Counter(), set()
    results, skipped = set(), 0
    for result in root.iter(SPACE + "UnitTestResult"):
        results.add(result.get("testId"))
        skipped += result.get("outcome") == "NotExecuted"
    for test in root.iter(SPACE + "UnitTest"):
        if test.get("id") in results:
            names[plain(test.get("name"))] += 1
            projects.add(pathlib.PureWindowsPath(test.find(SPACE + "TestMethod").get("codeBase")).stem)
    if len(projects) != 1:
        raise SystemExit(f"{path}: expected the tests of one project, found {sorted(projects)}")
    return projects.pop(), names, skipped


def main(folder):
    there = in_solution()
    if there != set(PROJECTS):
        raise SystemExit("The test projects of Mail2Pst.sln are not those that run here. Change the parts in ci.yml and PROJECTS in this file.\n"
                         f"Only in the solution, so never run: {sorted(there - set(PROJECTS))}. Only here: {sorted(set(PROJECTS) - there)}.")
    done, skips, faults = collections.defaultdict(collections.Counter), collections.Counter(), 0
    for path in sorted(pathlib.Path(folder).rglob("*.trx")):
        project, names, skipped = ran(path)
        print(f"{path.name}: {sum(names.values())} tests of {project}")
        done[project] += names
        skips[project] += skipped
    for project in PROJECTS:
        lists = list(pathlib.Path(folder).rglob(project + ".list"))
        whole = listed(lists[0]) if len(lists) == 1 else collections.Counter()
        missing, extra = whole - done[project], done[project] - whole
        print(f"{project}: {sum(whole.values())} in the list, {sum(done[project].values())} ran, {sum(missing.values())} missing, {sum(extra.values())} too many, {skips[project]} skipped themselves")
        for word, names in ("missing", missing), ("too many", extra):
            for name, count in list(names.items())[:20]:
                print(f"  {word}, {count} times: {name}")
        faults += not whole or bool(missing or extra)
    if set(done) - set(PROJECTS):
        raise SystemExit(f"Unknown projects: {sorted(set(done) - set(PROJECTS))}")
    return int(faults > 0)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1]))
