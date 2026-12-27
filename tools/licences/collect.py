# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Writes LICENSES-THIRD-PARTY.txt: every package in the released programs, with its licence text.

    python tools/licences/collect.py

Needs the packages on this computer: `npm ci` in desktop, `cargo fetch` in desktop/src-tauri and `dotnet restore` for the
command line. It names the packages that bring no text."""
import json
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "LICENSES-THIRD-PARTY.txt"
NAMES = re.compile(r"^(licen[cs]e|copying|notice|copyright|unlicense|third-party-notices)", re.I)


def run(*args, folder=ROOT):
    return subprocess.run(args, cwd=folder, check=True, capture_output=True, encoding="utf-8", shell=args[0] == "npm").stdout


def texts(folder):
    files = [p for p in sorted(folder.iterdir()) if p.is_file() and NAMES.match(p.name) and p.suffix.lower() not in (".spdx", ".json", ".rs", ".js")]
    for sub in ("LICENSES", "licenses"):
        if (folder / sub).is_dir():
            files += [p for p in sorted((folder / sub).iterdir()) if p.is_file()]
            break
    found = []
    for file in files:
        text = "\n".join(line.rstrip() for line in file.read_text("utf-8-sig", "replace").splitlines()).strip()
        if text:
            found.append(text)
    return found


def npm():
    lock = json.loads((ROOT / "desktop/package-lock.json").read_text("utf-8"))["packages"]
    for place, entry in lock.items():
        if place and not entry.get("dev") and not entry.get("optional") and not entry.get("devOptional"):
            folder = ROOT / "desktop" / place
            if not folder.is_dir():      # types and the like that only another package may bring
                if entry.get("peer"):
                    continue
                sys.exit(f"{place} is not installed: run npm ci in desktop")
            info = json.loads((folder / "package.json").read_text("utf-8"))
            author = info.get("author") or ""
            yield "npm", info["name"], info["version"], str(info.get("license")), author if isinstance(author, str) else author.get("name", ""), texts(folder)


def cargo():
    folder = ROOT / "desktop/src-tauri"
    tree = run("cargo", "tree", "--locked", "-e", "normal", "--target", "x86_64-pc-windows-msvc", "--prefix", "none", "-f", "{p}", folder=folder)
    used = {tuple(line.split()[:2]) for line in tree.splitlines() if line.strip()}
    meta = json.loads(run("cargo", "metadata", "--locked", "--format-version", "1", folder=folder))
    for p in sorted(meta["packages"], key=lambda p: (p["name"], p["version"])):
        if (p["name"], "v" + p["version"]) in used and p["source"]:
            who = ", ".join(re.sub(r"\s*<[^>]*>", "", a) for a in p["authors"]) or p["repository"] or ""
            yield "cargo", p["name"], p["version"], str(p["license"]), who, texts(Path(p["manifest_path"]).parent)


def nuget():
    assets = json.loads((ROOT / "src/Mail2Pst.Cli/obj/project.assets.json").read_text("utf-8"))
    folders = [Path(f) for f in assets["packageFolders"]]
    for key, entry in sorted(assets["libraries"].items()):
        if entry["type"] != "package":
            continue
        name, version = key.split("/")
        folder = next(f / entry["path"] for f in folders if (f / entry["path"]).is_dir())
        spec = next(folder.glob("*.nuspec")).read_text("utf-8-sig")
        said = re.search(r"<license[^>]*>([^<]+)</license>", spec) or re.search(r"<licenseUrl>([^<]+)</licenseUrl>", spec)
        right = re.search(r"<copyright>([^<]+)</copyright>", spec) or re.search(r"<authors>([^<]+)</authors>", spec)
        yield "nuget", name, version, said.group(1) if said else "?", right.group(1) if right else "", texts(folder)


def runtime():
    """The released converter brings .NET with it, from this package. `dotnet publish --self-contained` fetches it."""
    versions = sorted((Path.home() / ".nuget/packages/microsoft.netcore.app.runtime.win-x64").glob("10.*"), key=lambda p: [int(n) for n in p.name.split(".")])
    yield "nuget", "Microsoft.NETCore.App.Runtime", versions[-1].name, "MIT", ".NET Foundation and Contributors", texts(versions[-1])


def main():
    packages, bodies, missing = [], {}, []
    for kind, name, version, licence, who, found in [*runtime(), *nuget(), *npm(), *cargo()]:
        packages.append((kind, name, version, licence, who, [bodies.setdefault(t, len(bodies) + 1) for t in found]))
        if not found:
            missing.append(packages[-1])
    lines = ["Third-party software in ContinuMail Converter", "",
             "The app, the converter and the installer contain the packages below, each under its own licence.",
             "NOTICE says more about the parts that are changed or copied. Made by tools/licences/collect.py.",
             "The source of each package is on nuget.org, npmjs.com or crates.io under this name and version. That counts for those under MPL-2.0 too.",
             "A number in brackets is the licence text further down. A package without one has no such file, and the standard text of the",
             "named licence counts with the copyright line shown here.", ""]
    for kind, title in (("nuget", "Converter (.NET)"), ("npm", "App, user interface (npm)"), ("cargo", "App, Windows part (Rust). Some of these may not end up in the program")):
        lines += [title, "-" * len(title)]
        lines += [f"{n} {v}: {l}{'; ' + w if w else ''} {''.join(f'[{i}]' for i in ids)}".rstrip() for k, n, v, l, w, ids in packages if k == kind] + [""]
    for text, i in bodies.items():
        lines += ["=" * 100, f"[{i}] " + ", ".join(sorted({p[1] for p in packages if i in p[5]})), "=" * 100, text, ""]
    OUT.write_text("\n".join(lines) + "\n", "utf-8", newline="\n")
    print(f"{len(packages)} packages, {len(bodies)} different texts, {OUT.stat().st_size // 1024} KB")
    for p in missing:
        print("no text:", *p[:5])


if __name__ == "__main__":
    main()
