# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Damages the real result of a real run, one change at a time. Every change must fail by itself.

Needs MAIL2PST_CLI and MAIL2PST_VALIDATOR, the two tools of run.py. Without them the tests are skipped, and with
MAIL2PST_FIDELITY_REQUIRED=1, as in CI, they fail.
"""

import base64
import copy
import json
import os
import re
import sys
import tempfile
import time
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import compare
import run

ZEROS = "0" * 64


def both_tools():
    tools = [os.environ.get(name) for name in ("MAIL2PST_CLI", "MAIL2PST_VALIDATOR")]
    if not all(tools):
        if os.environ.get("MAIL2PST_FIDELITY_REQUIRED") == "1":
            raise AssertionError("MAIL2PST_CLI and MAIL2PST_VALIDATOR must name the two tools")
        raise unittest.SkipTest("MAIL2PST_CLI and MAIL2PST_VALIDATOR are not set")
    return tools


class Mutations(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tools = both_tools()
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
        self.assert_fails(self.setter("reply-to-several", "0x0050", None), "reply-to-several: changed:pst.0x0050")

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
        for name, check in (("smime-signed", "changed:pst.attachments[0].content"),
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
        self.assert_fails(self.setter("text-danish", "0x3FDE", 1252), "text-danish: changed:pst.0x3FDE")

    def test_a_removed_or_emptied_category_list(self):
        def remove(dump):
            del dump["associatedMessages"][0]["props"]["0x7C08"]

        def empty(dump):
            dump["associatedMessages"][0]["props"]["0x7C08"]["size"] = 0
        for change in (remove, empty):
            self.assert_fails(change, "run.hidden-item: Calendar/IPM.Configuration.CategoryList: 0x7C08")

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
        failed = self.failures(files={run.FOLDER: changed})
        self.assertGreater(len(failed), 10)
        self.assertIn("duplicate-names: mbox.open-multiparts", failed)

    def test_b_one_missing_closing_boundary(self):
        messages = compare.split_mbox(self.files[run.FOLDER])
        i = next(i for i, m in enumerate(messages) if b"<duplicate-names@example.com>" in m)
        boundary = compare.Entity(messages[i]).boundary.encode()
        self.assertIn(b"--" + boundary + b"--", messages[i])
        messages[i] = messages[i].replace(b"--" + boundary + b"--", b"")
        self.assertEqual(["duplicate-names: mbox.open-multiparts"],
                         self.failures(files={run.FOLDER: compare.join_mbox(messages)}))

    def test_b_an_export_that_failed(self):
        for code in (3, 4):
            failed = self.failures(exit_code=code)
            self.assertEqual(1, len(failed), failed)
            self.assertTrue(failed[0].startswith(f"run.export-outcome: exit code {code}"), failed)


class NativeMutations(unittest.TestCase):
    """The same for Outlook's own PST on its way back, where attached mail is stored as a file."""
    @classmethod
    def setUpClass(cls):
        tools, cases = both_tools(), run.load_cases(HERE / "cases", None)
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
        first, second = ([a["sha256"] for m in dump["messages"] for a in m["attachments"]] for dump in self.dumps)
        self.assertEqual(first, second)

    def test_the_real_result_has_no_unexpected_difference(self):
        self.assertEqual([], self.failures(self.dumps[0]))

    def test_another_hash_or_size_of_an_attached_mail(self):
        for name in ("forward-marked", "forward-unmarked", "nested-forward"):
            for key, value in (("sha256", ZEROS), ("size", 1)):
                dump = copy.deepcopy(self.dumps[0])
                message = next(m for m in dump["messages"] if m["props"].get("0x1035") == f"<{name}@example.com>")
                message["attachments"][0][key] = value
                self.assertEqual([f"native/outlook-eml/{name}: changed:pst.attachments[0].message"], self.failures(dump))


class OutlookChanges(unittest.TestCase):
    """What is listed as changed by Outlook must be what Outlook's own PST holds, not what our converter gives."""
    # 0x0E1D is not in Outlook's PST, and no icon in 0x1080 means the same as -1.
    NOT_STORED = {"pst.0x0E1D": "pst.0x0037", "pst.0x1080": None}

    @classmethod
    def setUpClass(cls):
        tools, source = both_tools(), run.NATIVE / "outlook-eml" / "input.pst"
        with tempfile.TemporaryDirectory(prefix="fidelity-") as folder:
            dump = run.Pipeline(*map(run.tool, tools), Path(folder)).dump(source)
        messages = json.loads(source.with_name("expected.json").read_text("utf-8"))["messages"]
        assert len(dump["messages"]) == len(messages)
        cls.messages = list(zip(dump["messages"], messages))

    def test_every_listed_mbox_value_follows_from_outlooks_file(self):
        """A plain reading of the dump: the body first, then pictures in it, then files, each as Outlook has it."""
        def tree(message):
            props = message["props"]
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
                    "header[content-id]": [f"<{content_id}>"] if content_id else "absent", "message": item["message"]})
            structure = body["type"]
            for kind, parts in (("related", shown), ("mixed", files)):
                if parts:
                    structure = f"multipart/{kind}({', '.join([structure, *(part['type'] for part in parts)])})"
            return structure, [body, *shown, *files]

        def value(message, name):
            props = message["props"]
            action = props.get("0x1081")
            structure, parts = tree(message)
            facts = {
                "header[subject]": [re.sub(r"\A\x01.", "", props.get("0x0037") or "", flags=re.S)],
                "state.read": bool(props["0x0E07"] & 1), "state.starred": props.get("0x1090") == 2,
                "state.replied": action in (102, 103), "state.forwarded": action == 104,
                "state.keywords": next((v for k, v in props.items() if k.endswith(":Keywords")), []),
                "structure": structure,
                "containers": [{"parameters": {}, "disposition": ["", None, {}], "encoding": None, "headers": {}}]
                * structure.count("multipart/")}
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
                    seen += 1
                    if name in self.NOT_STORED:
                        self.assertNotIn(name.removeprefix("pst."), message["props"])
                        self.assertEqual(listed[self.NOT_STORED[name]] if self.NOT_STORED[name] else -1, value)
                        continue
                    stored = found[name].actual
                    if name == "pst.0x0E06" and stated["case"] in ("empty-message", "no-date"):
                        stored = str(int(stored) // 10**7 * 10**7)  # A mail header has whole seconds.
                    self.assertEqual(stored, value)
        self.assertGreater(seen, 50)


if __name__ == "__main__":
    unittest.main()
