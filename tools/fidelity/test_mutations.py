# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Damages the real result of a real run, one change at a time. Every change must fail by itself.

Needs MAIL2PST_CLI and MAIL2PST_VALIDATOR, the two tools of run.py. Without them the tests are skipped, and with
MAIL2PST_FIDELITY_REQUIRED=1, as in CI, they fail.
"""

import base64
import copy
import email
import hashlib
import json
import os
import re
import sys
import tempfile
import time
import unittest
from datetime import datetime, timedelta
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import compare
import originals
import programs
import run

ZEROS = "0" * 64

class Mutations(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tools = programs.both()
        cls.cases = run.load_cases(HERE / "cases", None)
        with tempfile.TemporaryDirectory(prefix="fidelity-") as folder:
            pipeline = run.Pipeline(*map(run.tool, tools), Path(folder))
            started = int(time.time())
            mbox = Path(folder) / run.FOLDER
            mbox.write_bytes(compare.join_mbox([case.original for case in cls.cases]))
            cls.converted, pst = pipeline.convert(mbox)
            cls.dump = pipeline.dump(pst)
            cls.exported, cls.files = pipeline.export(pst)
            cls.window = compare.filetime(started), compare.filetime(time.time())
        assert not pipeline.problems, pipeline.problems

    def failures(self, dump=None, files=None, exit_code=None):
        judge = run.Judge("development", False)
        judge.window = self.window
        exported = self.exported if exit_code is None else self.exported._replace(exit=exit_code)
        run.judge_synthetic(self.cases, judge, self.converted, dump or self.dump, exported, files or self.files)
        judge.finish(self.cases)
        return judge.failures

    def damaged(self, change):
        """The failures after `change` was made to a copy of the dump."""
        dump = copy.deepcopy(self.dump)
        change(dump)
        self.assertNotEqual(self.dump, dump, "the change changed nothing")
        return self.failures(dump)

    def assert_fails(self, change, *expected):
        failed = self.damaged(change)
        self.assertEqual(len(expected), len(failed), failed)
        for wanted, line in zip(expected, failed):
            self.assertTrue(line == wanted or line.startswith(wanted + ":"), failed)

    @staticmethod
    def message(dump, name):
        return next(m for m in dump["messages"] if m["props"].get("0x1035") == f"<{name}@example.com>")

    def setter(self, name, key, value):
        def change(dump):
            props = self.message(dump, name)["props"]
            if value is None:
                del props[key]
            else:
                props[key] = value
        return change

    def test_the_real_result_has_no_unexpected_difference(self):
        self.assertEqual([], self.failures())

    # --- A: the dump ------------------------------------------------------------------------------

    def test_a_changed_importance_and_sensitivity(self):
        self.assert_fails(self.setter("text-danish", "0x0017", 2), "text-danish: pst.0x0017")
        self.assert_fails(self.setter("importance-high", "0x0017", 1), "importance-high: pst.0x0017")
        self.assert_fails(self.setter("text-danish", "0x0036", 2), "text-danish: pst.0x0036")

    def test_a_removed_reply_to(self):
        self.assert_fails(self.setter("reply-to-several", "0x004F", None), "reply-to-several: pst.0x004F")
        self.assert_fails(self.setter("reply-to-several", "0x0050", None), "reply-to-several: pst.0x0050")

    def test_a_removed_content_id(self):
        def change(dump):
            del self.message(dump, "inline-unused")["attachments"][0]["props"]["0x3712"]
        self.assert_fails(change, "inline-unused: pst.attachments[0].contentId")

    def test_a_another_folder(self):
        def change(dump):
            self.message(dump, "text-danish")["folder"] = ["Junk"]
        self.assert_fails(change, "text-danish: pst.folder")

    def test_a_reversed_order(self):
        self.assert_fails(lambda dump: dump["messages"].reverse(), "run.order-pst")

    def test_a_an_extra_hidden_item(self):
        def change(dump):
            dump["associatedMessages"].append({"folder": ["Fidelity"], "class": "IPM.Extra", "props": {},
                                               "recipients": [], "attachments": []})
        self.assert_fails(change, "run.hidden-items")

    def test_a_another_class(self):
        def change(dump):
            self.message(dump, "delay-notice")["class"] = "IPM.Garbage"
        failed = self.damaged(change)
        self.assertTrue(any(line.startswith("delay-notice: pst.class") for line in failed), failed)

    def test_a_another_attachment_hash(self):
        def change(dump):
            self.message(dump, "duplicate-names")["attachments"][1]["sha256"] = ZEROS
        self.assert_fails(change, "duplicate-names: pst.attachments[1].content")

    def test_a_another_attachment_hash_in_signed_mail(self):
        for name, check in (("smime-signed", "pst.attachments[0].content"),
                            ("smime-in-list", "pst.attachments[0].content")):
            def change(dump):
                self.message(dump, name)["attachments"][0]["sha256"] = ZEROS
            self.assert_fails(change, f"{name}: {check}")

    def test_a_removed_second_body_line(self):
        def change(dump):
            props = self.message(dump, "smime-signed")["props"]
            props["0x1000"] = props["0x1000"].split("\r\n")[0]
        self.assert_fails(change, "smime-signed: pst.0x1000", "smime-signed: pst.visible")

    def test_a_removed_or_wrong_derived_property(self):
        for key in ("0x0E04", "0x0E1D", "0x0C1E"):
            self.assert_fails(self.setter("text-danish", key, None), f"text-danish: pst.{key}")
        self.assert_fails(self.setter("text-danish", "{00062008-0000-0000-c000-000000000046}:0x8510", 99999),
                          "text-danish: pst.{00062008-0000-0000-C000-000000000046}:0x8510")
        for part, key, value in (("recipients", "0x3002", None), ("recipients", "0x5FFD", 3),
                                 ("attachments", "0x3703", None), ("attachments", "0x3704", None),
                                 ("attachments", "0x3704", "evil.exe")):
            def change(dump):
                props = self.message(dump, "duplicate-names")[part][0]["props"]
                if value is None:
                    del props[key]
                else:
                    props[key] = value
            self.assert_fails(change, f"duplicate-names: pst.{part}[0].{key}")

    def test_a_changed_flags_and_code_page(self):
        for name, flags in (("text-danish", 5), ("text-danish", 17), ("text-danish", 33), ("duplicate-names", 1)):
            self.assert_fails(self.setter(name, "0x0E07", flags), f"{name}: pst.0x0E07")
        self.assert_fails(self.setter("text-danish", "0x3FDE", 1252), "text-danish: pst.0x3FDE")

    def test_a_an_unreadable_value(self):
        def change(dump):
            self.message(dump, "text-danish")["props"]["0x0070"] = {"error": "bad"}
            dump["unverified"] += 1
        failed = self.damaged(change)
        self.assertTrue(failed[0].startswith("run.unreadable: "), failed)
        self.assertIn("text-danish: unverified:pst.0x0070", failed)

    # --- B: the export ----------------------------------------------------------------------------

    def test_b_missing_closing_boundaries(self):
        data = self.files[run.FOLDER]
        changed = re.sub(rb'(?m)^--[^\r\n]+--\r?\n', b"", data)
        self.assertNotEqual(data, changed)
        failed = self.failures(files={**self.files, run.FOLDER: changed})
        self.assertGreater(len(failed), 10)
        self.assertIn("duplicate-names: mbox.open-multiparts", failed)

    def test_b_one_missing_closing_boundary(self):
        messages = compare.split_mbox(self.files[run.FOLDER])
        i = next(i for i, m in enumerate(messages) if b"<duplicate-names@example.com>" in m)
        boundary = compare.Entity(messages[i]).boundary.encode()
        self.assertIn(b"--" + boundary + b"--", messages[i])
        messages[i] = messages[i].replace(b"--" + boundary + b"--", b"")
        self.assertEqual(["duplicate-names: mbox.open-multiparts"],
                         self.failures(files={**self.files, run.FOLDER: compare.join_mbox(messages)}))

    def test_b_a_tag_table_that_is_gone_or_wrong(self):
        gone = {k: v for k, v in self.files.items() if k != run.TAG_TABLE}
        wrong = {**self.files, run.TAG_TABLE: self.files[run.TAG_TABLE].replace(b"project-x", b"project-y")}
        setting = {**self.files, run.PREFS: self.files[run.PREFS].replace(b'.tag", "project-x"', b'.tag", "project-y"')}
        colour = {**self.files, run.PREFS: re.sub(rb'(\.color", "#).', rb'\1x', self.files[run.PREFS], count=1)}
        self.assertNotIn(self.files, (wrong, setting, colour))
        message = "run.export-tags: the tag table does not agree with the keywords of the mail"
        self.assertEqual(message, self.failures(files=gone)[0])      # and the report speaks of tags that are not there
        for files in (wrong, setting, colour):
            self.assertEqual([message], self.failures(files=files))

    def test_b_an_export_that_failed(self):
        for code in (1, 3):      # 0 is right: a tag without a colour is an accepted limit
            failed = self.failures(exit_code=code)
            self.assertEqual(1, len(failed), failed)
            self.assertTrue(failed[0].startswith(f"run.export-outcome: exit code {code}"), failed)


class NativeMutations(unittest.TestCase):
    """The same for Outlook's own PST on its way back, with attached mail in it."""
    @classmethod
    def setUpClass(cls):
        tools, cases = programs.both(), run.load_cases(HERE / "cases", None)
        cls.source, cls.fixture, cls.members = next(
            entry for entry in run.load_native(run.NATIVE, cases) if entry[0].parent.name == "outlook-eml")
        cls.dumps = []
        for _ in range(2):  # Twice, because nothing in it may be random.
            with tempfile.TemporaryDirectory(prefix="fidelity-") as folder:
                pipeline = run.Pipeline(*map(run.tool, tools), Path(folder))
                exported, cls.files = pipeline.export(cls.source)
                mbox = Path(folder) / cls.fixture["folder"]
                mbox.write_bytes(run.second_mbox(compare.split_mbox(cls.files[cls.fixture["folder"]])))
                cls.dumps.append(pipeline.dump(pipeline.convert(mbox)[1]))

    def failures(self, dump):
        judge = run.Judge("development", False)
        judge.add_pst(self.members, judge.read_dump(dump, self.fixture["hiddenItems"]), [self.fixture["folder"]])
        judge.finish(self.members)
        # Only the PST side is judged here, so what was recorded for the export did not run.
        return [line for line in judge.failures if ": not-run:" not in line and ": unused-change:mbox" not in line]

    def test_two_runs_store_the_same_attached_mail(self):
        first, second = ([[originals.rest(mail) for mail in originals.attached_mails(m)] for m in dump["messages"]] for dump in self.dumps)
        self.assertTrue(any(first))
        self.assertEqual(first, second)

    def test_the_real_result_has_no_unexpected_difference(self):
        self.assertEqual([], self.failures(self.dumps[0]))

    def test_the_last_line_break_and_nothing_else(self):
        for text, fails in ((lambda t: t.rstrip("\r\n"), False), (lambda t: t + "\r\n", True), (lambda t: t.replace("wrong", "right"), True)):
            dump = copy.deepcopy(self.dumps[0])
            props = next(m for m in dump["messages"] if m["props"].get("0x1035") == "<broken-boundary@example.com>")["props"]
            props["0x1000"] = text(props["0x1000"])
            self.assertEqual(fails, "native/outlook-eml/broken-boundary: pst.0x1000" in self.failures(dump))

    def test_every_character_of_a_mail_with_a_wrong_boundary(self):
        """The export states plain text for it. That excuses the header and nothing in the text."""
        case = next(c for c in self.members if c.name.endswith("/broken-boundary"))
        mail = next(m for m in map(bytes, compare.split_mbox(self.files[self.fixture["folder"]])) if b"<broken-boundary@example.com>" in m)

        def failed(result):
            checks, unused = compare.apply_changes(compare.check_mbox(case.original, result, case.expected), case.changes)
            return [c.id for c in checks if c.status != "pass"]
        self.assertEqual([], failed(mail))
        start, text = mail.index(b"--other"), b"--other\nContent-Type: text/plain; charset=utf-8\n\nText behind a wrong boundary\n--other--"
        self.assertEqual(text, mail[start:].replace(b"\r\n", b"\n").rstrip(b"\n"))
        for place in range(start, start + len(mail[start:].rstrip(b"\r\n"))):
            if mail[place] in b"\r\n":
                continue
            self.assertTrue(failed(mail[:place] + mail[place + 1:]), mail[place - 5:place + 5])
        self.assertTrue(failed(mail.replace(b"Content-Type: text/plain;", b"Content-Type: text/html;", 1)))

    def test_only_that_mail_may_lose_its_parts(self):
        """A mail whose boundary is right keeps its parts, and no statement can say otherwise."""
        groups = [c for c in self.members if compare.Entity(c.original).structure().startswith("multipart/")]
        plain = [c.name.rsplit("/")[-1] for c in self.members for change in c.changes
                 if change["check"] == "mbox.structure" and not str(change["value"]).startswith("multipart/")]
        self.assertEqual(["broken-boundary"], plain)
        self.assertGreater(len(groups), 10)

    def test_the_type_of_a_related_group_and_nothing_else(self):
        case = next(c for c in self.members if c.name.endswith("/nested-related"))
        mail = next(m for m in map(bytes, compare.split_mbox(self.files[self.fixture["folder"]])) if b"<nested-related@example.com>" in m)
        stated = re.search(rb'(?i)multipart/related;[^:]*?\btype="?(text/html)"?', mail)

        def failed(result):
            checks, _ = compare.apply_changes(compare.check_mbox(case.original, result, case.expected), case.changes)
            return "mbox.containers" in [c.id for c in checks if c.status != "pass"]
        self.assertFalse(failed(mail))
        self.assertTrue(failed(mail[:stated.start(1)] + b"text/plain" + mail[stated.end(1):]))

    def test_another_value_in_an_attached_mail(self):
        for name, level in (("forward-marked", 0), ("forward-unmarked", 0), ("nested-forward", 0), ("nested-forward", 1)):
            for key in ("0x1000", "0x0037", "0x1035"):
                dump = copy.deepcopy(self.dumps[0])
                message = next(m for m in dump["messages"] if m["props"].get("0x1035") == f"<{name}@example.com>")
                list(originals.attached_mails(message))[level]["props"][key] = "other"
                place = "pst." + "attachments[0].message." * (level + 1) + key
                self.assertIn(f"native/outlook-eml/{name}: {place}", self.failures(dump))

    def test_an_attached_mail_that_became_a_file(self):
        for name in ("forward-marked", "forward-unmarked", "nested-forward"):
            dump = copy.deepcopy(self.dumps[0])
            message = next(m for m in dump["messages"] if m["props"].get("0x1035") == f"<{name}@example.com>")
            message["attachments"][0].update(method=1, message=None, sha256=ZEROS, size=1)
            self.assertIn(f"native/outlook-eml/{name}: pst.attachments[0].message", self.failures(dump))


def received(props):
    """0x0E06 as a mail header writes it."""
    return (datetime(1601, 1, 1) + timedelta(seconds=int(props["0x0E06"]) // 10**7)).strftime("%a, %d %b %Y %H:%M:%S +0000")


class OutlookChanges(unittest.TestCase):
    """What is listed as changed by Outlook must be what Outlook's own PST holds, not what our converter gives."""
    # 0x0E1D is not in Outlook's PST, and no icon in 0x1080 means the same as -1.
    NOT_STORED = {"pst.0x0E1D": "pst.0x0037", "pst.0x1080": None}

    @classmethod
    def setUpClass(cls):
        tools, source = programs.both(), run.NATIVE / "outlook-eml" / "input.pst"
        with tempfile.TemporaryDirectory(prefix="fidelity-") as folder:
            dump = run.Pipeline(*map(run.tool, tools), Path(folder)).dump(source)
        messages = json.loads(source.with_name("expected.json").read_text("utf-8"))["messages"]
        assert len(dump["messages"]) == len(messages)
        cls.messages = list(zip(dump["messages"], messages))

    def test_every_listed_mbox_value_follows_from_outlooks_file(self):
        """A plain reading of the dump: the body first, then pictures in it, then files, each as Outlook has it."""
        def tree(message):
            props = message["props"]
            # What Outlook's copy of the header fields says the body was.
            said = email.message_from_string(props.get("0x007D") or "").get_content_type()
            body = {"type": "text/html" if "0x1013" in props else "text/plain"}
            if "0x1013" in props:
                body["content"] = base64.b64decode(props["0x1013"]["base64"]).decode("utf-8").rstrip("\r\n")
            shown, files = [], []
            for item in message["attachments"]:
                of = item["props"]
                picture = bool((of.get("0x3714") or 0) & 4)
                content_id = of.get("0x3712")
                (shown if picture else files).append({
                    "type": "message/rfc822" if item["method"] == 5 else of.get("0x370E"), "name": of.get("0x3707"),
                    "disposition": "inline" if picture else "attachment", "content": item["sha256"],
                    # Outlook has no property for a description, so the dump has none.
                    "header[content-description]": "absent",
                    "header[content-id]": [f"<{content_id}>"] if content_id else "absent", "message": item["message"]})
            structure = body["type"]
            for kind, parts in (("related", shown), ("mixed", files)):
                if parts:
                    structure = f"multipart/{kind}({', '.join([structure, *(part['type'] for part in parts)])})"
            if said == "multipart/alternative" and "0x1013" in props and not shown and not files:
                structure = f"multipart/alternative({structure})"
            if said == "multipart/encrypted" and "0x1000" not in props and "0x1013" not in props:
                return f"multipart/encrypted({', '.join(part['type'] for part in files)})", files
            if (props.get("0x001A") or "").upper() == "REPORT.IPM.NOTE.IPNRN":
                # RFC 8098, from what Outlook noted: who read it, the mail that asked, and how it was read.
                structure = "multipart/report(text/plain, message/disposition-notification)"
                files.append({"type": "message/disposition-notification", "content": (
                    f"Final-Recipient: rfc822; {props['0x0C1F']}\nOriginal-Message-ID: {props['0x1042']}\n"
                    f"Disposition: {props['0x0081']}; {props['0x0080']}\nX-Display-Name: {props['0x0C1A']}\n\n")})
            if (props.get("0x001A") or "").startswith("IPM.Schedule.Meeting."):
                structure = "multipart/alternative(text/html, text/calendar)"
                # Outlook has the text as RTF, of which the dump gives the hash, and as words.
                body = {"type": "text/html", "content": f"<p>{props['0x3FD9']}</p>"}
                text = calendar(message)
                files.append({"type": "text/calendar", "content": text, "parameters": {"method": re.search("METHOD:(.*)", text)[1]}})
            return structure, [body, *shown, *files]

        def calendar(message):
            """RFC 5545, from the properties of Outlook (MS-OXOCAL) and nothing else."""
            props = message["props"]
            own, meeting = "{00062002-0000-0000-c000-000000000046}:", "{6ed8da90-450b-101b-98da-00aa003f1305}:"
            kind = props["0x001A"].removeprefix("IPM.Schedule.Meeting.")
            method = {"Request": "REQUEST", "Canceled": "CANCEL"}.get(kind, "REPLY")

            def at(value):
                return (datetime(1601, 1, 1) + timedelta(microseconds=int(value) // 10)).strftime("%Y%m%dT%H%M%SZ")

            def person(name, address, more=""):
                return f';CN="{name}"{more}:mailto:{address}'
            # The dump has the hash of the ID, so the ID must be the one with this hash.
            uid = "uid-budget@example.com"
            stored = bytes.fromhex("040000008200E00074C5B7101A82E008") + bytes(20) + (len(uid) + 13).to_bytes(4, "little")
            stored += b"vCal-Uid\x01\0\0\0" + uid.encode("ascii") + b"\0"
            self.assertEqual(props[meeting + "0x0003"]["sha256"], hashlib.sha256(stored).hexdigest())
            author = props["0x0042"], props["0x0065"]
            caller = [(r["name"], r["address"]) for r in message["recipients"] if (r["props"].get("0x5FFD") or 0) & 2]
            guests = [(r["name"], r["address"]) for r in message["recipients"] if not (r["props"].get("0x5FFD") or 0) & 2]
            lines = ["BEGIN:VCALENDAR", "PRODID:-//ContinuMail//EN", "VERSION:2.0", f"METHOD:{method}", "BEGIN:VEVENT", f"UID:{uid}",
                     "DTSTAMP:" + at(props[meeting + ("0x0001" if method == "REPLY" else "0x001A")]),
                     "DTSTART:" + at(props[own + "0x820D"]), "DTEND:" + at(props[own + "0x820E"]),
                     f"SEQUENCE:{props[own + '0x8201']}", "SUMMARY:" + re.sub(r"\A\x01.", "", props["0x0037"], flags=re.S),
                     f"LOCATION:{props[own + '0x8208']}"]
            if method == "CANCEL":
                lines.append("STATUS:CANCELLED")
            lines.append("ORGANIZER" + person(*(caller or [author])[0]))
            if method == "REPLY":
                said = {"Pos": "ACCEPTED", "Tent": "TENTATIVE", "Neg": "DECLINED"}[kind.removeprefix("Resp.")]
                lines.append("ATTENDEE" + person(*author, f";PARTSTAT={said}"))
            else:
                asked = ";RSVP=TRUE" if props["0x0063"] else ""
                lines += ["ATTENDEE" + person(*guest, f";PARTSTAT=NEEDS-ACTION{asked}") for guest in guests]
            if props[own + "0x8200"]:
                # MS-OXOCAL has PidLidSendMeetingAsIcal, for which RFC 5545 has no place: a PtypBoolean, 4 bytes in a PST.
                value = base64.b64encode((1).to_bytes(4, "little")).decode("ascii")
                lines.append(f"X-CONTINUMAIL-VALUE:0006200200000000c000000000000046/8200/000B/{value}")
            lines += ["END:VEVENT", "END:VCALENDAR"]
            # The seal is the hash of all other lines.
            lines.insert(-2, "X-CONTINUMAIL-SEAL:" + hashlib.sha256("\n".join(lines).encode("utf-8")).hexdigest().upper())
            return "".join(line[:75] + "".join(
                "\n " + line[i:i + 74] for i in range(75, len(line), 74)) + "\n" for line in lines)

        def value(message, name):
            props = message["props"]
            action = props.get("0x1081")
            structure, parts = tree(message)
            facts = {
                "header[subject]": [re.sub(r"\A\x01.", "", props.get("0x0037") or "", flags=re.S)],
                "state.read": bool(props["0x0E07"] & 1), "state.starred": props.get("0x1090") == 2,
                "state.replied": action in (102, 103), "state.forwarded": action == 104,
                "state.keywords": next((v for k, v in props.items() if k.endswith(":Keywords")), []),
                "header[delivery-date]": [received(props)] if "0x0039" not in props else "absent",
                "structure": structure,
                "containers": [{"parameters": {}, "disposition": ["", None, {}], "encoding": None, "headers": {}}]
                * structure.count("multipart/")}
            if name in ("outside-parts", "protected[1.1]"):
                # A signature covers exact bytes, and Outlook has no trace of them but the parts.
                self.assertNotIn("multipart/signed", json.dumps(message))
                self.assertNotIn("This is an S/MIME signed message", json.dumps(message))
                return [] if name == "outside-parts" else "absent"
            if name in facts:
                return facts[name]
            index, rest = re.fullmatch(r"parts\[(\d+)\]\.(.+)", name).groups()
            if int(index) >= len(parts):
                return "absent"
            part = parts[int(index)]
            return value(part["message"], rest[len("message."):]) if rest.startswith("message.") else part[rest]
        seen = 0
        for message, stated in self.messages:
            for change in stated.get("outlookChange", []):
                if change["check"].startswith("mbox."):
                    with self.subTest(stated["case"], check=change["check"]):
                        seen += 1
                        self.assertEqual(value(message, change["check"][len("mbox."):]), change["value"])
        self.assertGreater(seen, 50)

    def test_every_listed_pst_value_is_in_outlooks_file(self):
        cases = {case.name: case for case in run.load_cases(HERE / "cases", None)}
        seen = 0
        for message, stated in self.messages:
            found = {c.id: c for c in compare.check_pst(message, cases[stated["case"]].expected)}
            listed = {c["check"]: c["value"] for c in stated.get("outlookChange", []) if c["check"].startswith("pst.")}
            for name, value in listed.items():
                with self.subTest(stated["case"], check=name):
                    seen, props = seen + 1, message
                    if name in self.NOT_STORED:
                        self.assertNotIn(name.removeprefix("pst."), message["props"])
                        self.assertEqual(listed[self.NOT_STORED[name]] if self.NOT_STORED[name] else -1, value)
                        continue
                    if name.endswith("0x007D[delivery-date]"):
                        # The only place for this time in a mail. The next PST has it among the header fields.
                        for _ in range(name.count("attachments[0].message.")):
                            props = props["attachments"][0]["message"]
                        self.assertEqual([["Delivery-Date", received(props["props"])]], value)
                        continue
                    stored = found[name].actual
                    if name.endswith("0x0E06") and stated["case"] in ("empty-message", "no-date", "nested-forward"):
                        stored = str(int(stored) // 10**7 * 10**7)  # A mail header has whole seconds.
                    self.assertEqual(stored, value)
        self.assertGreater(seen, 50)


if __name__ == "__main__":
    unittest.main()
