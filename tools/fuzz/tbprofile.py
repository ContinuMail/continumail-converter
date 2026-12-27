# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Writes a Thunderbird profile from a case, and collects the facts that the PST must show."""

import json
import random
import re
import urllib.parse

import mailgen
import pimgen

MAIL_TYPES = {"none": "Mail", "pop3": "Mail", "imap": "ImapMail"}
MORK = '// <!-- <mdb:mork:z v="1.4"/> -->\n'
COLUMNS = {"subject": "81", "sender": "82", "message-id": "83", "date": "86", "flags": "88", "priority": "89", "msgOffset": "9C", "storeToken": "AF",
           "dateReceived": "AE", "junkscore": "B4", "keywords": "B5", "offlineMsgSize": "9D", "size": "87", "numMsgs": "A1", "folderName": "B1",
           "searchStr": "C1", "searchFolderUri": "C2", "searchOnline": "C3", "UIDValidity": "A8", "version": "AB", "gm": "D0"}
STANDARD_TAGS = {"$label1": "Important", "$label2": "Work", "$label3": "Personal", "$label4": "To Do", "$label5": "Later"}


def mork(value):
    """A value between brackets. Mork escapes these three, and writes other bytes as $ and two digits."""
    out = ""
    for byte in value.encode("utf-8"):
        out += "\\" + chr(byte) if chr(byte) in ")\\$" else chr(byte) if 32 <= byte < 127 else f"${byte:02X}"
    return out


def cells(values):
    return "".join(f"(^{COLUMNS[name]}={mork(value)})" for name, value in values.items() if value is not None)


def index(info, rows):
    """An index as Thunderbird writes it, with one row for each mail."""
    names = "".join(f"({code}={name})" for name, code in COLUMNS.items())
    text = [MORK, "< <(a=c)> // (f=iso-8859-1)\n  (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)\n"
            f"  (9F=ns:msg:db:row:scope:dbfolderinfo:all)(A0=ns:msg:db:table:kind:dbfolderinfo)\n  {names}>\n"]
    if rows:
        text.append("{1:^80 {(k^96:c)(s=9)} \n" + "".join(f"  [{i:X}{cells(row)}]\n" for i, row in enumerate(rows, 1)) + "}\n")
    text.append("{1:^9F {(k^A0:c)(s=9u)} \n  [1" + cells({"version": "1", **info}) + "]}\n")
    return "".join(text).encode("ascii")


def file_name(name):
    """The name that Thunderbird gives a folder on the disk. It uses a number for what a file system does not take."""
    safe = re.fullmatch(r"[\w &()+,=@\[\]{}~'!-]([\w &()+,=@\[\]{}~'!.-]*[\w&()+,=@\[\]{}~'!-])?", name) and len(name.encode()) <= 55 and not name.startswith((" ", "."))
    reserved = re.fullmatch(r"(?i)(con|prn|aux|nul|com\d|lpt\d)", name) or re.search(r"(?i)\.(msf|sbd|dat|html?)$", name)
    if safe and not reserved:
        return name
    number = 0
    for letter in name:                              # any stable number will do
        number = (number * 37 + ord(letter)) & 0xFFFFFFFF
    return f"{number:08x}"


def account_name(account):
    return account.get("name") or account.get("email") or account["host"]


def server_root(account):
    if account["type"] == "imap":
        return f"imap://{urllib.parse.quote(account['email'], safe='')}@{account['host']}"
    user = "nobody" if account["type"] == "none" else urllib.parse.quote(account["email"], safe="")
    return f"mailbox://{user}@{urllib.parse.quote(account['host'])}"


def folder_uri(account, path):
    """Thunderbird makes the address of a local folder from the names on the disk (nsEscape.cpp, url_Path)."""
    return server_root(account) + "".join("/" + urllib.parse.quote(file_name(part), safe="+-._").replace("~", "%7E") for part in path)


class Written:
    """What is on the disk and what it means."""

    def __init__(self):
        self.mails = []          # {"facts", "folder", "state", "raw", "file", "from", "to"}
        self.folders = {}        # path: kind
        self.events, self.tasks, self.contacts, self.groups, self.searches = [], [], [], [], []
        self.sources = []        # for a config: {"path", "type", "targetFolderPath", "msfPath"}
        self.calendars, self.books = [], []


def mbox_entry(raw, stamp, eol):
    quoted = re.sub(rb"(?m)^(>*From )", rb">\1", raw)
    if not quoted.endswith(b"\n"):
        quoted += eol
    return stamp + eol + quoted + eol


def account_directory(account):
    return f"{MAIL_TYPES[account['type']]}/{account.get('dir') or account['host']}"


def write(case, root):
    root.mkdir(parents=True)
    prefs, done, tags = [], Written(), {k: n for k, n, _ in case.get("tags", [])}

    def pref(key, value):
        prefs.append(f'user_pref("{key}", {json.dumps(value, ensure_ascii=False)});')
    for key, name, colour in case.get("tags", []):
        pref(f"mailnews.tags.{key}.tag", name)
        if colour:
            pref(f"mailnews.tags.{key}.color", colour)
    accounts = case.get("accounts", [])
    pref("mail.accountmanager.accounts", ",".join(a["id"] for a in accounts))
    for n, account in enumerate(accounts, 1):
        write_account(case, root, account, n, pref, done, tags)
    write_searches(case, root, done, accounts)
    for cal in case.get("calendars", []):
        for key, value in (("name", cal["name"]), ("type", "storage"), ("uri", "moz-storage-calendar://"), ("color", "#a8c2e1")):
            pref(f"calendar.registry.{cal['id']}.{key}", value)
    if case.get("calendars"):
        path = root / "calendar-data" / "local.sqlite"
        store = pimgen.Store(path)
        for cal in case["calendars"]:
            for event in cal.get("events", []):
                store.event(cal["id"], event)
                done.events.append({"facts": pimgen.event_facts(event), "calendar": cal["name"]})
            for task in cal.get("tasks", []):
                store.task(cal["id"], task)
                done.tasks.append({"facts": pimgen.task_facts(task), "calendar": cal["name"]})
            done.calendars.append({"storePath": str(path), "calId": cal["id"], "includeAppointments": bool(cal.get("events")), "includeTasks": bool(cal.get("tasks")),
                                   "appointmentFolderPath": ["Calendar", cal["name"]], "taskFolderPath": ["Tasks", cal["name"]]})
        store.close()
    for book in case.get("books", []):
        pref(f"ldap_2.servers.{book['key']}.filename", book["file"])
        if book["file"] != "abook.sqlite":
            pref(f"ldap_2.servers.{book['key']}.description", book["name"])
            pref(f"ldap_2.servers.{book['key']}.dirType", 101)
        pimgen.write_book(root / book["file"], book)
        mails = {c["id"]: c for c in book["cards"]}
        done.contacts += [{"facts": pimgen.contact_facts(c), "book": book["name"]} for c in book["cards"]]
        done.groups += [{"name": g["name"], "members": [[mails[m].get("fn", ""), next(iter(pimgen.mail_order(mails[m])), None)] for m in g["members"]],
                         "id": g["id"], "book": book["name"]} for g in book.get("lists", [])]
        done.books.append({"path": str(root / book["file"]), "format": "thunderbird-sqlite", "targetFolderPath": ["Contacts", book["name"]]})
    (root / "prefs.js").write_text("// Mozilla User Preferences\n" + "\n".join(prefs) + "\n", "utf-8", newline="\n")
    return done


def write_account(case, root, account, n, pref, done, tags):
    directory = account_directory(account)
    for key, value in (("type", account["type"]), ("hostname", account["host"]), ("name", account_name(account)), ("directory-rel", "[ProfD]" + directory),
                       ("userName", account.get("email") or "nobody")):
        pref(f"mail.server.server{n}.{key}", value)
    pref(f"mail.account.{account['id']}.server", f"server{n}")
    if account.get("email"):
        pref(f"mail.account.{account['id']}.identities", f"id{n}")
        pref(f"mail.identity.id{n}.useremail", account["email"])
    top = root / directory
    top.mkdir(parents=True, exist_ok=True)
    for folder in account["folders"]:
        path = folder["path"]
        place = top.joinpath(*(file_name(part) + ".sbd" for part in path[:-1]), file_name(path[-1]))
        place.parent.mkdir(parents=True, exist_ok=True)
        shown = (account_name(account), *path)
        done.folders[shown] = folder
        maildir, eol = folder.get("store") == "maildir", b"\n" if folder.get("lf") else b"\r\n"
        has_index = folder.get("msf", True) or file_name(path[-1]) != path[-1]       # otherwise nothing would say the name
        rows, offset, data = [], 0, []
        for i, recipe in enumerate(folder["mails"]):
            state = recipe.get("state", {})
            recipe = {**recipe, "lf": bool(folder.get("lf"))}
            raw = mailgen.render(recipe)
            if not maildir and not raw.endswith(b"\n"):
                raw += eol                       # an mbox cannot say that a mail ends without a line break
            if maildir:
                token = f"{1700000000 + i}.{re.sub(r'[^A-Za-z0-9]', '', recipe['id'])}.eml"
                (place / "cur").mkdir(parents=True, exist_ok=True)
                (place / "cur" / token).write_bytes(raw)
                span = (0, len(raw))
            else:
                token = str(offset)
                entry = mbox_entry(raw, b"From - Mon Jan 05 10:15:00 2026", eol)
                data.append(entry)
                span = (offset, offset + len(entry))
                offset += len(entry)
            junk = state.get("junk")
            rows.append({"subject": recipe.get("subject"), "message-id": recipe["msgid"].strip("<>") if recipe.get("msgid") else None,
                         "flags": f"{mailgen.status_bits(state) | (0x80 if account['type'] == 'imap' else 0):x}", "storeToken": token,
                         "msgOffset": None if maildir else f"{int(token):x}", "keywords": " ".join(state.get("tags", [])) or None,
                         "junkscore": None if junk is None else "100" if junk else "0", "size": f"{len(raw):x}",
                         "offlineMsgSize": f"{len(raw):x}" if account["type"] == "imap" else None})
            known = has_index or recipe.get("inline")       # "inline": the lines X-Mozilla-Status are in the mail
            if not has_index:
                state = {k: v for k, v in state.items() if k != "junk"}      # only the index file says this
            facts = {**mailgen.facts(recipe), "ref": (" / ".join([directory.split("/")[-1], *path]), i + 1)}
            done.mails.append({"facts": facts, "folder": [account_directory(account).split("/")[-1], *path], "state": state if known else None, "raw": raw,
                               "file": str((place / "cur" / token if maildir else place).relative_to(root)).replace("\\", "/"), "span": span,
                               "tags": [tags.get(t) or STANDARD_TAGS.get(t) or t for t in state.get("tags", [])]})
        if maildir:
            for part in ("cur", "tmp"):
                (place / part).mkdir(parents=True, exist_ok=True)
        else:
            place.write_bytes(b"".join(data))
        msf = place.with_name(place.name + ".msf")
        if has_index:
            msf.write_bytes(index({"numMsgs": f"{len(rows):x}", "folderName": path[-1], "UIDValidity": "7" if account["type"] == "imap" else None}, rows))
        done.sources.append({"path": str(place), "type": "maildir" if maildir else "mbox", "targetFolderPath": [account_directory(account).split("/")[-1], *path],
                             **({"msfPath": str(msf)} if has_index else {})})


def write_searches(case, root, done, accounts):
    known = {a["id"]: a for a in accounts}
    entries = ["version=1"]
    for search in case.get("searches", []):
        account = known[search["account"]]
        scope = "|".join(folder_uri(known[a], path) for a, path in search["scope"])
        place = root / account_directory(account) / (file_name(search["name"]) + ".msf")
        place.write_bytes(index({"flags": "24", "folderName": search["name"], "searchStr": search["terms"], "searchFolderUri": scope, "searchOnline": "0"}, []))
        entries += ["uri=" + folder_uri(account, [search["name"]]), "scope=" + scope, "terms=" + search["terms"], "searchOnline=false"]
        done.searches.append({"name": search["name"], "account": account_name(account), "terms": search["terms"],
                              "scope": [[account_name(known[a]), *path] for a, path in search["scope"]]})
    if len(entries) > 1:
        (root / "virtualFolders.dat").write_text("\n".join(entries) + "\n", "utf-8", newline="\n")


# --- Damage ---------------------------------------------------------------------------------------

def damage(case, root):
    """Changes files after they were written. Returns [(file, first changed byte, last changed byte)]; the end is None when all after it moved."""
    done = []
    files = sorted(p for p in root.rglob("*") if p.is_file())
    for change in case.get("damage", []):
        chosen = [p for p in files if p.name == change["file"] or str(p.relative_to(root)).replace("\\", "/") == change["file"]]
        if not chosen:
            continue
        path = chosen[0]
        data = bytearray(path.read_bytes())
        if not data:
            continue
        at = int(change["at"] * (len(data) - 1))
        size = min(change.get("size", 1), len(data) - at)
        rng, moved = random.Random(change["seed"]), False
        if change["op"] == "flip":
            data[at] ^= 1 << rng.randrange(8)
            size = 1
        elif change["op"] == "noise":
            data[at:at + size] = rng.randbytes(size)
        elif change["op"] == "zero":
            data[at:at + size] = bytes(size)
        elif change["op"] == "cut":
            del data[at:]
            moved = True
        elif change["op"] == "remove":
            del data[at:at + size]
            moved = True
        elif change["op"] == "repeat":
            data[at:at] = data[at:at + size]
            moved = True
        path.write_bytes(data)
        done.append({"file": str(path.relative_to(root)).replace("\\", "/"), "op": change["op"], "at": at, "size": size, "moved": moved})
    return done
