# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests for run.py with stand-in tools, so they need neither the converter nor the PST reader."""

import contextlib
import io
import json
import os
import sys
import tempfile
import textwrap
import unittest
from hashlib import sha256
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import run

# The stand-in "PST" is the mbox itself. FAKE_* variables make the tools misbehave.
FAKE_CLI = """
import json, os, pathlib, shutil, sys
args = sys.argv[1:]
out = pathlib.Path(args[args.index("--output") + 1])
out.mkdir(parents=True, exist_ok=True)
if args[0] == "convert":
    if os.environ.get("FAKE_CONVERT_FAILS"):
        print(json.dumps({"type": "error", "message": "boom"})); sys.exit(1)
    config = json.loads(pathlib.Path(args[args.index("--config") + 1]).read_text("utf-8"))
    shutil.copy(config["outputs"][0]["sources"][0]["path"], out / "Fidelity.pst")
    report = json.loads(os.environ.get("FAKE_REPORT", "{}"))
    (out / "conversion-report.json").write_text(json.dumps(report), "utf-8")
    done = {"type": "done", "report": str(out / "conversion-report.json")}
    done.update(json.loads(os.environ.get("FAKE_DONE", "{}")))
    print(json.dumps(done)); sys.exit(int(os.environ.get("FAKE_EXIT", "0")))
data = pathlib.Path(args[args.index("--input") + 1]).read_bytes()
old, new = os.environ.get("FAKE_REPLACE", "|").split("|")
if old:
    data = data.replace(old.encode(), new.encode())
(out / "Fidelity").write_bytes(data)
print(json.dumps({"type": "done"}))
"""
FAKE_VALIDATOR = """
import os, sys
assert sys.argv[1] == "--dump"
print(os.environ["FAKE_DUMP"])
"""


def message(number, text, message_id=True, subject=True):
    head = [f"Message-ID: <{number}@example.com>"] if message_id else []
    head += [f"Subject: Mail {number}"] if subject else []
    return ("\r\n".join(head) + f"\r\n\r\n{text}\r\n").encode()


def dumped(number, text, **changes):
    props = {"0x1035": f"<{number}@example.com>", "0x0037": f"Mail {number}", "0x1000": text + "\r\n"}
    props.update(changes)
    return {"folder": ["Fidelity"], "class": "IPM.Note", "props": {k: v for k, v in props.items() if v is not None},
            "recipients": [], "attachments": []}


def expectation(number, text, **changes):
    return {"description": "x", "outcome": "complete", "pst": {"0x0037": f"Mail {number}"}, "visible": [text],
            "recipients": [], "attachments": [], "mbox": {}, "knownFailures": [], **changes}


class RunTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        (self.root / "cli.py").write_text(textwrap.dedent(FAKE_CLI), "utf-8")
        (self.root / "validator.py").write_text(textwrap.dedent(FAKE_VALIDATOR), "utf-8")
        (self.root / "native").mkdir()
        self.environment = {}
        self.case("one", message(1, "First"), expectation(1, "First"))
        self.case("two", message(2, "Second"), expectation(2, "Second"))
        self.dump = {"schemaVersion": 1, "opened": True, "unverified": 0, "errors": [], "associatedMessages": [],
                     "messages": [dumped(1, "First"), dumped(2, "Second")]}

    def case(self, name, original, expected):
        folder = self.root / "cases" / name
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "input.eml").write_bytes(original)
        (folder / "expected.json").write_text(json.dumps(expected), "utf-8")

    def run_it(self, *extra):
        self.environment["FAKE_DUMP"] = json.dumps(self.dump)
        os.environ.update(self.environment)
        self.addCleanup(lambda: [os.environ.pop(key, None) for key in self.environment])
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            code = run.main(["--cli", str(self.root / "cli.py"), "--validator", str(self.root / "validator.py"),
                             "--cases", str(self.root / "cases"), "--native", str(self.root / "native"),
                             "--output", str(self.root / "out"), *extra])
        return code, output.getvalue()

    def test_faithful_run_passes_and_says_native_fixtures_are_missing(self):
        code, text = self.run_it()
        self.assertEqual(0, code, text)
        self.assertIn("No Outlook- or Thunderbird-created fixtures", text)

    def test_release_mode_fails_without_native_fixtures(self):
        code, text = self.run_it("--mode", "release")
        self.assertEqual(1, code)
        self.assertIn("run.native", text)

    def test_loss_in_one_message_is_reported_beside_the_others(self):
        self.environment["FAKE_REPLACE"] = "First|Fir"
        self.dump["messages"][1]["props"]["0x0037"] = "Mail"
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("one: mbox.parts[0].content", text)
        self.assertIn("two: pst.0x0037", text)

    def test_missing_and_extra_messages_fail_on_both_sides(self):
        self.dump["messages"][0] = dumped(9, "Stranger")
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("one: pst.message", text)
        self.assertIn("run.unmatched-pst", text)

    def test_failed_conversion_is_unverified_for_every_case(self):
        self.environment["FAKE_CONVERT_FAILS"] = "1"
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("run.convert", text)
        for case in ("one", "two"):
            self.assertIn(f"{case}: unverified:pst.message", text)
            self.assertIn(f"{case}: unverified:mbox.message", text)

    def test_unreadable_dump_is_unverified(self):
        (self.root / "validator.py").write_text("print('not json')", "utf-8")
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("one: unverified:pst.message", text)

    def test_export_that_is_no_mbox_is_unverified(self):
        self.environment["FAKE_REPLACE"] = "From - Mon Jan 01 00:00:00 2024|Lost"
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("run.export: the mbox does not start", text)
        self.assertIn("one: unverified:mbox.message", text)

    def test_missing_tool_is_an_error(self):
        (self.root / "cli.py").unlink()
        self.assertEqual(2, self.run_it()[0])

    def test_empty_or_unknown_selection_is_an_error(self):
        self.assertEqual(2, self.run_it("--case", "three")[0])

    def test_a_mandatory_run_refuses_a_part_of_the_corpus(self):
        self.environment["MAIL2PST_FIDELITY_REQUIRED"] = "1"
        self.assertEqual(2, self.run_it("--case", "one")[0])
        self.assertEqual(0, self.run_it()[0])

    def test_single_case(self):
        self.dump["messages"].pop()
        code, text = self.run_it("--case", "one")
        self.assertEqual(0, code, text)

    def test_outcome_must_match_what_the_run_claimed(self):
        self.case("two", message(2, "Second"), expectation(2, "Second", outcome="incomplete"))
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("two: outcome", text)

    def test_outcome_comes_from_the_issue_for_that_message(self):
        self.case("two", message(2, "Second"), expectation(2, "Second", outcome="incomplete"))
        self.environment["FAKE_DONE"] = json.dumps({"type": "incomplete", "outcome": "incomplete"})
        self.environment["FAKE_EXIT"] = "4"
        self.environment["FAKE_REPORT"] = json.dumps(
            {"issues": [{"code": "x", "origin": "Converter", "itemReference": "message 2"}]})
        code, text = self.run_it()
        self.assertEqual(0, code, text)
        self.environment["FAKE_REPORT"] = json.dumps(
            {"issues": [{"code": "x", "origin": "Converter", "itemReference": "folder"}]})
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("run.outcome", text)

    def test_exit_code_must_agree_with_the_outcome(self):
        self.environment["FAKE_DONE"] = json.dumps({"outcome": "complete"})
        self.environment["FAKE_EXIT"] = "4"
        self.assertIn("run.convert-exit", self.run_it()[1])

    def test_pending_checks_are_listed_in_development(self):
        self.case("one", message(1, "First"), expectation(
            1, "First", pst={"0x0037": {"value": "Mail 1", "pendingNative": True}}))
        code, text = self.run_it()
        self.assertEqual(0, code, text)
        self.assertIn("one: pst.0x0037", text)
        self.assertIn("pending-native:pst.0x0037", self.run_it("--mode", "release")[1])

    def test_known_failures_are_listed_by_finding(self):
        self.case("one", message(1, "First"), expectation(1, "First", knownFailures=[
            {"check": "pst.0x0037", "expected": "Mail 1", "actual": "Mail", "finding": "FID-004", "stage": "1B"}]))
        self.dump["messages"][0]["props"]["0x0037"] = "Mail"
        code, text = self.run_it()
        self.assertEqual(0, code, text)
        self.assertRegex(text, r"FID-004.*one")

    def test_a_known_failure_that_gets_worse_fails(self):
        self.case("one", message(1, "First"), expectation(1, "First", knownFailures=[
            {"check": "mbox.parts[0].content", "expected": "First", "actual": "Fir", "finding": "X", "stage": "1B"}]))
        self.environment["FAKE_REPLACE"] = "First|Fir"
        self.assertEqual(0, self.run_it()[0])
        self.environment["FAKE_REPLACE"] = "First|F"
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("one: changed:mbox.parts[0].content", text)
        self.environment["FAKE_REPLACE"] = "|"
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("one: fixed:mbox.parts[0].content", text)

    def test_notices_are_printed_and_never_fail(self):
        self.dump["notices"] = [{"stage": "message", "notice": "whole file"}]
        self.dump["messages"][0]["notices"] = ["the message has no recipient table"]
        self.dump["associatedMessages"] = [{"folder": ["Calendar"], "class": "IPM.X", "props": {}, "recipients": [],
                                            "attachments": [], "notices": ["Missing Sub-Node Tree on message"]}]
        code, text = self.run_it()
        self.assertEqual(0, code, text)
        for notice in ("whole file", "the message has no recipient table", "Missing Sub-Node Tree on message"):
            self.assertIn(notice, text)
        self.assertNotIn("notice", self.run_it("--mode", "release")[1].lower().split("failed:")[1])

    def test_an_error_in_a_hidden_item_fails(self):
        self.dump["associatedMessages"] = [{"folder": ["Calendar"], "class": "IPM.X", "props": {}, "error": "bad"}]
        self.dump["unverified"] = 1
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("run.hidden-item: Calendar/IPM.X: bad", text)

    def test_unreadable_values_outside_the_checks_fail_in_release(self):
        self.dump["messages"][0]["props"]["0x1234"] = {"error": "bad"}
        self.dump["unverified"] = 1
        code, text = self.run_it()
        self.assertEqual(0, code, text)
        self.assertIn("one: props.0x1234: bad", text)
        self.assertIn("run.unreadable", self.run_it("--mode", "release")[1])

    def test_errors_of_the_whole_file_and_a_wrong_count_fail(self):
        self.dump["errors"], self.dump["unverified"] = [{"stage": "folder table", "error": "bad"}], 1
        self.assertIn("run.dump-error: folder table: bad", self.run_it()[1])
        self.dump["errors"], self.dump["unverified"] = [], 3
        self.assertIn("run.unreadable-count", self.run_it()[1])

    def test_known_failure_with_an_unknown_prefix_is_an_error(self):
        self.case("one", message(1, "First"), expectation(1, "First", knownFailures=[
            {"check": "ps.0x0037", "expected": 1, "actual": 2, "finding": "FID-004", "stage": "1B"}]))
        self.assertIn("one: not-run:ps.0x0037", self.run_it()[1])

    def test_metrics_count_duplicate_payloads(self):
        attachment = {"method": 1, "props": {"0x3707": "a"}, "size": 3, "message": None,
                      "sha256": sha256(b"abc").hexdigest()}
        original = (b"Message-ID: <1@example.com>\r\nSubject: Mail 1\r\n"
                    b"Content-Type: application/octet-stream; name=a\r\n\r\nabc")
        self.case("one", original, expectation(1, "", visible=[]))
        self.dump["messages"][0]["attachments"] = [attachment, attachment]
        self.run_it()
        metrics = json.loads((self.root / "out" / "metrics.json").read_text("utf-8"))
        self.assertEqual(1, metrics["unexpectedDuplicatePayloads"])
        self.assertEqual({"source": 1, "pst": 2}, metrics["attachmentOccurrences"])
        self.assertGreater(metrics["inputBytes"], 0)
        self.assertGreater(metrics["peakMemoryBytes"]["convert"], 0)
        self.assertGreater(metrics["peakTemporaryDiskBytes"], 0)

    def native(self, name, source, content, messages):
        folder = self.root / "native" / name
        folder.mkdir()
        (folder / source).write_bytes(content)
        (folder / "expected.json").write_text(json.dumps(
            {"description": "x", "outcome": "complete", "messages": messages}), "utf-8")

    def test_thunderbird_mbox_fixture(self):
        self.native("tb", "input.mbox", b"From - x\r\n" + message(1, "First") + b"\r\n",
                    [expectation(1, "First", match={"messageId": "<1@example.com>"})])
        self.dump["messages"].pop()
        self.assertIn("native/tb[0]", self.run_it("--case", "one", "--verbose")[1])

    def test_outlook_pst_fixture_is_exported_and_converted_back(self):
        content = b"From - x\r\n" + message(1, "First") + b"\r\n"
        self.native("ol", "input.pst", content, [expectation(1, "First", match={"messageId": "<1@example.com>"},
                                                             mbox={"headers": {"Subject": ["Mail 1"]}})])
        self.dump["messages"].pop()
        code, text = self.run_it("--case", "one")
        self.assertEqual(0, code, text)
        self.environment["FAKE_REPLACE"] = "Mail 1|Mail"
        code, text = self.run_it("--case", "one")
        self.assertIn("native/ol[0]: mbox.header[subject]", text)

    def test_native_fixture_without_input_is_an_error(self):
        (self.root / "native" / "broken").mkdir()
        self.assertEqual(2, self.run_it()[0])


class Matching(unittest.TestCase):
    @staticmethod
    def key(message_id=None, subject=None, text="", same=None):
        return run.Key(message_id, subject, text, same)

    def test_order_does_not_matter(self):
        wanted = [self.key("<1>", "a"), self.key("<2>", "b")]
        self.assertEqual({0: 1, 1: 0}, run.match(wanted, [self.key("<2>", "b"), self.key("<1>", "a")]))

    def test_repeated_id_is_told_apart_by_subject_then_text(self):
        wanted = [self.key("<1>", "a", "x"), self.key("<1>", "b", "y"), self.key("<1>", "b", "z")]
        found = [self.key("<1>", "b", "..z.."), self.key("<1>", "b", "..y.."), self.key("<1>", "a", "x")]
        self.assertEqual({0: 2, 1: 1, 2: 0}, run.match(wanted, found))

    def test_without_id_the_subject_decides_even_when_an_id_was_invented(self):
        self.assertEqual({0: 0}, run.match([self.key(None, "a")], [self.key("<made-up>", "a")]))

    def test_without_id_and_subject_the_text_decides(self):
        self.assertEqual({0: 1}, run.match([self.key(text="note")], [self.key("<9>", "z"), self.key(text="a note")]))

    def test_empty_message_is_the_one_without_anything(self):
        wanted = [self.key("<1>", "a"), self.key()]
        self.assertEqual({0: 0, 1: 1}, run.match(wanted, [self.key("<1>", "a"), self.key()]))

    def test_identical_copies_are_paired_and_a_lost_copy_is_noticed(self):
        wanted = [self.key("<1>", "a", "x", b"same"), self.key("<1>", "a", "x", b"same")]
        self.assertEqual({0: 0, 1: 1}, run.match(wanted, [self.key("<1>", "a", "x")] * 2))
        self.assertEqual({0: 0}, run.match(wanted, [self.key("<1>", "a", "x")]))

    def test_ambiguous_messages_are_left_unmatched(self):
        wanted = [self.key("<1>", "a", "x"), self.key("<1>", "a", "x")]
        self.assertEqual({}, run.match(wanted, [self.key("<1>", "a", "x")] * 2))


if __name__ == "__main__":
    unittest.main()
