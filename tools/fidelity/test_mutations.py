# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Damages the real result of a real run, one change at a time. Every change must fail by itself.

Needs MAIL2PST_CLI and MAIL2PST_VALIDATOR, the two tools of run.py. Without them the tests are skipped, and with
MAIL2PST_FIDELITY_REQUIRED=1, as in CI, they fail.
"""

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


class OutlookChanges(unittest.TestCase):
    """What is listed as changed by Outlook must be what Outlook's own PST holds, not what our converter gives."""
    # 0x0E1D is not in Outlook's PST, and no icon in 0x1080 means the same as -1.
    NOT_STORED = {"pst.0x0E1D": "pst.0x0037", "pst.0x1080": None}

    def test_every_listed_pst_value_is_in_outlooks_file(self):
        tools, source = both_tools(), run.NATIVE / "outlook-eml" / "input.pst"
        with tempfile.TemporaryDirectory(prefix="fidelity-") as folder:
            dump = run.Pipeline(*map(run.tool, tools), Path(folder)).dump(source)
        cases = {case.name: case for case in run.load_cases(HERE / "cases", None)}
        messages = json.loads(source.with_name("expected.json").read_text("utf-8"))["messages"]
        self.assertEqual(len(dump["messages"]), len(messages))
        seen = 0
        for message, stated in zip(dump["messages"], messages):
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
