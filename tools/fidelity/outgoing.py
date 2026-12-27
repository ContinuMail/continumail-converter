# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Checks the view that shows the recipient in Sent, Drafts, Templates and Unsent Messages.

FOLDERS says for each folder of a profile whether Thunderbird shows the recipient there, and why. The stored view is compared
with the one that Outlook 16 made itself (see CONVERSION-FIDELITY.md), through the independent PST reader. The rest of the
PST must be the same as without a view, and the export, a clean copy and `accept` must work as they do without one.

    python tools/fidelity/outgoing.py --cli <Mail2Pst.Cli> --validator <pst-validate> [--keep <new folder>]
"""

import argparse
import base64
import collections
import hashlib
import json
import re
import struct
import sys
import tempfile
import xml.etree.ElementTree
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent / "fuzz")]

import tbprofile
import tools

NAME, CLASS = "Compact with recipient", "IPM.Microsoft.FolderDesign.NamedView"
KIND = "0020060000000000c000000000000046"
# SHA-256 of the two descriptions of the columns in Outlook's own item, whose name is "Sent" and whose time is 224045602.
COLUMNS = "88d3109b3eda796a6693909f916119e393b93c83b17d18fa"
XML = "d17058995c97c7915b1177e801a18891e1243a98388c3cc2"

SENT, DRAFTS, QUEUE, INBOX, TEMPLATES, ARCHIVE = 0x200, 0x400, 0x800, 0x1000, 0x400000, 0x4000
ALICE = {"id": "account1", "type": "imap", "host": "imap.example.com", "email": "alice@example.com", "name": "alice@example.com"}
BO = {"id": "account2", "type": "pop3", "host": "pop.example.org", "email": "bo@example.org", "name": "bo@example.org"}
LOCAL = {"id": "account3", "type": "none", "host": "Local Folders", "name": "Local Folders"}
# account, path, shows the recipient, how Thunderbird knows it, mails, flags in the index, flags in the list of folders, setting
FOLDERS = [
    (ALICE, "INBOX", False, "the Inbox", 3, INBOX, INBOX, None),
    (ALICE, "Sent", True, "the server says so, in the index", 3, SENT, None, None),
    (ALICE, "Sent/2025", True, "below Sent", 2, 0, None, None),
    (ALICE, "Sendt post", True, "the server says so, in the list of folders", 3, 0, SENT, None),
    (ALICE, "Afsendt (tom)", True, "an empty folder for sent mail", 0, SENT, SENT, None),
    (ALICE, "Drafts", True, "the server says so", 2, DRAFTS, DRAFTS, None),
    (ALICE, "Templates", True, "the setting of the account", 1, 0, 0, "stationery_folder"),
    (ALICE, "Sent Items", False, "only a name, which says nothing on a mail server", 2, 0, 0, None),
    (ALICE, "Archives", False, "the archive", 2, ARCHIVE, ARCHIVE, None),
    (ALICE, "Customers", False, "a folder of the user", 2, 0, 0, None),
    (BO, "Inbox", False, "the Inbox", 2, 0, None, None),
    (BO, "Sent", True, "an empty Sent", 0, 0, None, None),
    (BO, "Gesendete Objekte", True, "the setting of the account", 3, 0, None, "fcc_folder"),
    (BO, "Gesendete Objekte/Alt", True, "below the folder for sent mail", 2, 0, None, None),
    (BO, "Drafts", True, "its name", 1, 0, None, None),
    (BO, "Templates", True, "its name", 1, 0, None, None),
    (BO, "Archives", False, "the archive", 2, 0, None, None),
    (LOCAL, "Inbox", False, "the Inbox", 2, 0, None, None),
    (LOCAL, "Sent", True, "its name", 3, 0, None, None),
    (LOCAL, "Sent/2024", True, "below Sent", 2, 0, None, None),
    (LOCAL, "Sent/2024/May", True, "below Sent", 1, 0, None, None),
    (LOCAL, "Drafts", True, "its name", 2, 0, None, None),
    (LOCAL, "Templates", True, "its name", 1, 0, None, None),
    (LOCAL, "Unsent Messages", True, "its name", 2, 0, None, None),
    (LOCAL, "Archives", False, "the archive", 2, 0, None, None),
    (LOCAL, "Recipes", False, "a folder of the user", 2, 0, None, None),
    (LOCAL, "Recipes/Sent", False, "its name says nothing below another folder", 2, 0, None, None),
]
PEOPLE = ["Anna Holm", "Carl Dahl", "Eva Friis", "Georg Lund"]


def write_profile(root, folders=FOLDERS, lost=False):
    """`lost`: the Inbox of Alice lists a mail that is not on this computer."""
    prefs, listed, sources, number = [], {}, [], 0

    def pref(key, value):
        prefs.append(f'user_pref("{key}", {json.dumps(value, ensure_ascii=False)});')
    accounts = [a for a in (ALICE, BO, LOCAL) if any(f[0] is a for f in folders)]
    pref("mail.accountmanager.accounts", ",".join(a["id"] for a in accounts))
    for n, account in enumerate(accounts, 1):
        for key, value in (("type", account["type"]), ("hostname", account["host"]), ("name", account["name"]), ("userName", account.get("email", "nobody")),
                           ("directory-rel", "[ProfD]" + tbprofile.account_directory(account))):
            pref(f"mail.server.server{n}.{key}", value)
        pref(f"mail.account.account{n}.server", f"server{n}")
        if "email" in account:
            pref(f"mail.account.account{n}.identities", f"id{n}")
            pref(f"mail.identity.id{n}.useremail", account["email"])
    for account, path, outgoing, _, mails, flags, cached, setting in folders:
        parts = path.split("/")
        file = (root / tbprofile.account_directory(account)).joinpath(*(p + ".sbd" for p in parts[:-1]), parts[-1])
        file.parent.mkdir(parents=True, exist_ok=True)
        data, rows, own = bytearray(), [], account.get("email", "alice@example.com")
        for i in range(mails):
            number += 1
            person = PEOPLE[i % 4]
            other = f"{person} <{person.split()[0].lower()}@example.net>"
            me = f"{own.split('@')[0].title()} Owner <{own}>"
            sender, to = (me, other + (", Second Person <second@example.net>" if i == 2 else "")) if outgoing else (other, me)
            shown = "; ".join(re.findall(r"([^<,]+?) <", to)) if outgoing else person
            subject = f"Must show: {shown}"
            raw = (f"Message-ID: <outgoing{number}@example.com>\r\nDate: {number % 28 + 1:02} Nov 2026 10:{i:02}:00 +0000\r\nFrom: {sender}\r\nTo: {to}\r\n"
                   f"Subject: {subject}\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n"
                   f"A mail in {account['name']}/{path}.\r\n").encode()
            rows.append({"subject": subject, "message-id": f"outgoing{number}@example.com", "flags": "81" if account["type"] == "imap" else "1",
                         "storeToken": str(len(data)), "msgOffset": f"{len(data):x}", "size": f"{len(raw):x}", "offlineMsgSize": f"{len(raw):x}" if account["type"] == "imap" else None})
            data += tbprofile.mbox_entry(raw, b"From - Mon Nov 02 10:15:00 2026", b"\r\n")
        file.write_bytes(data)
        if lost and account is ALICE and path == "INBOX":
            rows.append({"subject": "not here", "message-id": "lost@example.com", "flags": "1", "size": "100"})
        imap = account["type"] == "imap"
        msf = file.with_name(file.name + ".msf")
        msf.write_bytes(tbprofile.index({"numMsgs": f"{len(rows):x}", "folderName": parts[-1], "UIDValidity": "7" if imap else None, "flags": f"{flags | (0x2004 if imap else 4):x}"}, rows))
        if cached is not None:
            listed[str(msf)] = {"flags": cached | (0x2004 if imap else 4), "totalMsgs": len(rows)}
        if setting:
            pref(f"mail.identity.id{account['id'][-1]}.{setting}", tbprofile.folder_uri(account, parts))
        sources.append({"path": str(file), "type": "mbox", "targetFolderPath": [account["host"], *parts], "msfPath": str(msf)})
    (root / "prefs.js").write_text("\n".join(prefs) + "\n", "utf-8", newline="\n")
    (root / "folderCache.json").write_text(json.dumps(listed), "utf-8")
    return sources


def place(folder):
    return (folder[0]["host"], *folder[1].split("/"))      # the converter names an account by its directory


def blob(value):
    return base64.b64decode(value["base64"])


def described(columns, xml):
    """What is wrong when the binary columns are not those of the XML. No document has the binary form: this is how it was found."""
    root, wrong = xml, []
    shown = [(c.findtext("heading"), int(c.findtext("width"))) for c in root.iter("column") if c.findtext("heading")]
    count, at, stored = struct.unpack_from("<I", columns, 0x74)[0], 0x78, []
    for heading, _ in sorted(shown, key=lambda c: columns.find(bytes([len(c[0])]) + c[0].encode("ascii"))):
        text = bytes([len(heading)]) + heading.encode("ascii")
        at = columns.find(text, at) + len(text)
        stored.append((heading, struct.unpack_from("<I", columns, at + 10)[0]))
        text = bytes([len(heading)]) + heading.encode("utf-16-le")
        at = columns.find(text, at) + len(text)
    order = struct.unpack_from(f"<{count + 3}I", columns, at + 4)
    if count != len(shown) or order[0] != count or [stored[i] for i in order[1:count + 1]] != shown:
        wrong.append(f"columns {[stored[i] for i in order[1:count + 1] if i < len(stored)]}, XML {shown}")
    if order[count + 1] != 1 or stored[order[count + 2]][0] != root.findtext("orderby/order/heading"):
        wrong.append("not sorted by the same column")
    if ("To", "urn:schemas:httpmail:displayto") not in [(c.findtext("heading"), c.findtext("prop")) for c in root.iter("column")] or bytes.fromhex("1e000000040e") not in columns:
        wrong.append("no recipient")
    return wrong


def judge(dump, wanted):
    """[(folder, what is wrong)] for the views of a PST. `wanted`: the folders that must have one."""
    wrong = [("PST", str(dump["errors"]))] if dump["errors"] or dump["unverified"] else []
    views = [m for m in dump["associatedMessages"] if m["class"].startswith("IPM.Microsoft.FolderDesign")]
    wrong += [("/".join(p), f"{n} views, expected {wanted.count(p)}") for p in {*wanted, *(tuple(v["folder"]) for v in views)}
              if (n := sum(tuple(v["folder"]) == p for v in views)) != wanted.count(p)]
    for folder in dump["folders"]:
        has = folder["props"].get("0x36E0")
        want = bytes(8) + (NAME + "\0").encode("utf-16-le") if tuple(folder["path"]) in wanted else None
        if (blob(has) if has else None) != want:
            wrong.append(("/".join(folder["path"]), "0x36E0 is wrong"))
    ids = collections.Counter()
    for view in views:
        props, where = view["props"], "/".join(view["folder"])
        exact = {"0x001A": CLASS, "0x0037": NAME, "0x0E07": 0x49, "0x0E17": 0, "0x6833": "{00062000-0000-0000-c000-000000000046}", "0x6834": 0, "0x683A": 8, "0x7003": 0}
        wrong += [(where, f"{key}: expected {value}, found {props.get(key)}") for key, value in exact.items() if props.get(key) != value]
        if extra := sorted({*props} ^ {*exact, "0x0E08", "0x3007", "0x3008", "0x300B", "0x6835", "0x683C", "0x683D", "0x683F", "0x6842"}):
            wrong.append((where, f"missing or not expected: {extra}"))
            continue
        columns, xml, made = blob(props["0x6835"]), blob(props["0x683C"]), int(props["0x683D"])
        minutes = made // 600_000_000
        if made % 600_000_000 or not 0 <= int(props["0x3007"]) - made < 1_200_000_000:
            wrong.append((where, "0x683D is not the minute in which the item was made"))
        same = xml.replace(NAME.encode(), b"Sent").replace(f"<viewtime>{minutes}<".encode(), b"<viewtime>224045602<")
        if not hashlib.sha256(columns).hexdigest().startswith(COLUMNS) or not hashlib.sha256(same).hexdigest().startswith(XML):
            wrong.append((where, "the columns are not those of Outlook"))
        else:
            wrong += [(where, w) for w in described(columns, xml_of(xml))]
        if blob(props["0x683F"]).hex() != KIND:
            wrong.append((where, "0x683F is wrong"))
        ids.update([props["0x6842"]["sha256"], props["0x300B"]["sha256"]])
        wrong += [(where, f"{key} has not 16 bytes") for key in ("0x6842", "0x300B") if props[key]["size"] != 16]
    if repeated := [i for i, n in ids.items() if n > 1]:
        wrong.append(("PST", f"{len(repeated)} ids are used more than once"))
    return wrong


def xml_of(data):
    return xml.etree.ElementTree.fromstring(data)


def without_views(dump):
    """Everything in the PST but the views and what is made anew in every run: times, ids, and the seal of a kept original (0x6610)."""
    dump = json.loads(json.dumps(dump))
    dump["associatedMessages"] = [m for m in dump["associatedMessages"] if m["class"] != CLASS]
    store = blob(dump["store"]["0x0FF9"])       # inside every id of a folder

    def clean(value):
        if isinstance(value, list):
            return [clean(v) for v in value]
        if not isinstance(value, dict):
            return value
        if "base64" in value and "size" in value:
            return blob(value).replace(store, b"STORE").hex()
        return {k: v["size"] if k == "0x6610" else clean(v) for k, v in value.items() if k not in ("0x36E0", "0x3007", "0x3008", "0x300B", "0x0071")}
    return clean(dump)


def differences(a, b, path=""):
    if type(a) is type(b) and isinstance(a, dict):
        return [d for k in sorted({*a, *b}) for d in (differences(a[k], b[k], f"{path}/{k}") if k in a and k in b else [f"{path}/{k} is in one only"])]
    if type(a) is type(b) and isinstance(a, list) and len(a) == len(b):
        return [d for i, (x, y) in enumerate(zip(a, b)) for d in differences(x, y, f"{path}/{i}")]
    return [] if a == b else [f"{path}: {str(a)[:80]} and {str(b)[:80]}"]


def run_all(cli, validator, work):
    runner, wrong = tools.Tools(cli, validator), []
    wanted = [place(f) for f in FOLDERS if f[2]]

    def convert(name, expected, outcomes=("complete",), **how):
        run, _, psts = runner.convert(work / name, **how)
        if len(psts) != 1 or run.final.get("outcome") not in outcomes:
            wrong.append((name, "run", f"exit {run.code}, {run.final.get('outcome')}, {[i['code'] for i in run.final.get('issues', [])]}, {len(psts)} PST: {run.stderr[-300:]}"))
            return None, None
        dump = runner.dump(psts[0], work / name / "read")[0]
        if not dump:
            wrong.append((name, "read", "the reader cannot read the PST"))
            return None, None
        wrong.extend((name, *w) for w in judge(dump, expected))
        return psts[0], dump

    sources = write_profile(work / "profile")
    outputs = [{"name": "A", "maxSizeMB": 1000, "includeEmptyFolders": True, "sources": sources}]
    by_profile = convert("by profile", wanted, profile=work / "profile")
    # As the app does it.
    by_config = convert("by config", wanted, config={"profilePath": str(work / "profile"), "outputs": outputs})
    # Without the profile only the index of a folder counts.
    convert("without the profile", [place(f) for f in FOLDERS if f[0] is ALICE and f[1] in ("Sent", "Sent/2025", "Afsendt (tom)", "Drafts")], config={"outputs": outputs})

    # The same mail, in folders that are for nothing in particular.
    plain = [(f[0], *f[1:5], 0, 0, None) for f in FOLDERS if f[0] is ALICE]
    marked = [(f[0], *f[1:5], SENT if f[2] else 0, None, None) for f in FOLDERS if f[0] is ALICE]
    pair = []
    for name, folders in (("plain", plain), ("marked", marked)):
        found = write_profile(work / f"profile {name}", folders)
        pair.append(convert(name, [place(f) for f in folders if f[2]] if name == "marked" else [], config={"profilePath": str(work / f"profile {name}"), "outputs": [{**outputs[0], "sources": found}]}))
    if all(p[1] for p in pair):
        wrong += [("plain and marked", "differ", d) for d in differences(without_views(pair[0][1]), without_views(pair[1][1]))]
        mail = []
        for name, (pst, _) in zip(("plain", "marked"), pair):
            run, folder = runner.export(pst, work / name / "export")
            wrong += [("export", name, i["code"]) for i in run.final.get("issues", [])]
            mail.append({str(p.relative_to(folder)): re.sub(rb"(?m)^From - .*$", b"", p.read_bytes()) for p in folder.rglob("*") if p.is_file() and "Mail" in p.parts} if folder else run.stderr)
        if not mail[0] or mail[0] != mail[1]:
            wrong.append(("export", "mail", "not the same with and without the views"))

    for name, (pst, dump) in (("by profile", by_profile), ("by config", by_config)):
        if not pst:
            continue
        (work / f"clean {name}").mkdir()
        copy = work / f"clean {name}" / "copy.pst"
        run = tools.execute([*runner.cli, "clean-copy", "--input", str(pst), "--output", str(copy)], work / f"clean {name}")
        after = runner.dump(copy, work / f"clean {name}")[0] if copy.is_file() else None
        views = [[m for m in d["associatedMessages"] if m["class"] == CLASS] for d in (dump, after or dump)]
        if run.code or not after or judge(after, wanted) or views[0] != views[1]:
            wrong.append(("clean-copy", name, f"exit {run.code}: {run.stdout[-300:]}"))

    # A mail that was never downloaded holds the PST back until it is accepted.
    write_profile(work / "profile lost", lost=True)
    pst, dump = convert("lost", wanted, outcomes=("incomplete",), profile=work / "profile lost")
    if pst:
        holder = next(p for p in pst.parents if ".partial-" in p.name)
        run = tools.execute([*runner.cli, "accept", "--partial", str(holder)], work / "accept")
        left = [p for p in (work / "lost" / "out").glob("*.pst")]
        after = runner.dump(left[0], work / "accept")[0] if left else None
        if run.code or not after or after != dump:
            wrong.append(("accept", "PST", f"exit {run.code}, {len(left)} PST: {run.stdout[-300:]}{run.stderr[-300:]}"))
    return wrong, by_profile[1]


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--cli", required=True)
    parser.add_argument("--validator", required=True)
    parser.add_argument("--keep", type=Path, help="a new folder for all files of the run")
    options = parser.parse_args(arguments)
    sys.stdout.reconfigure(encoding="utf-8")
    with tempfile.TemporaryDirectory(prefix="outgoing-", ignore_cleanup_errors=True) as temp:
        wrong, dump = run_all(options.cli, options.validator, options.keep or Path(temp))
    for line in wrong:
        print("FAIL " + " | ".join(line))
    views = sum(m["class"] == CLASS for m in dump["associatedMessages"]) if dump else 0
    print(f"{len(FOLDERS)} folders, {views} with the view, {len(wrong)} differences")
    return 1 if wrong or not views else 0


if __name__ == "__main__":
    sys.exit(main())
