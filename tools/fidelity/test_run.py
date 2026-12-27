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
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import compare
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
if os.environ.get("FAKE_REVERSE"):
    data = b"".join(b"From - " + part for part in reversed(data.split(b"From - ")[1:]))
mail = out / os.environ.get("FAKE_ROOT", "Mail/ContinuMail")
mail.mkdir(parents=True, exist_ok=True)
(mail / os.environ.get("FAKE_FOLDER", "Fidelity")).write_bytes(data)
(out / "prefs.js").write_text('user_pref("mail.server.server1.directory-rel", "[ProfD]%s");' % os.environ.get("FAKE_PREFS", "Mail/ContinuMail"), "utf-8")
print(json.dumps({"type": "done", **json.loads(os.environ.get("FAKE_EXPORT_DONE", "{}"))}))
sys.exit(int(os.environ.get("FAKE_EXPORT_EXIT", "0")))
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
    props = {"0x1035": f"<{number}@example.com>", "0x0037": f"Mail {number}", "0x1000": text + "\r\n", "0x0E07": 1}
    props.update({"0x001A": "IPM.Note", "0x0E1D": f"Mail {number}"})
    props.update(changes)
    return {"folder": ["Fidelity"], "class": "IPM.Note", "props": {k: v for k, v in props.items() if v is not None},
            "recipients": [], "attachments": []}


CATEGORIES = {"folder": ["Calendar"], "class": "IPM.Configuration.CategoryList", "recipients": [], "attachments": [],
              "props": {"0x7C08": {"sha256": "0" * 64, "size": 244}}}


def expectation(number, text, **changes):
    pst = {key: "absent" for key in compare.CORE_PROPERTIES}
    pst.update({"0x0037": f"Mail {number}", "0x1035": f"<{number}@example.com>", "0x1000": text + "\r\n",
                "0x0E07": {"mask": compare.CORE_MASK, "value": 1}, **changes.pop("pst", {})})
    return {"description": "x", "outcome": "complete", "class": "IPM.Note", "pst": pst, "visible": [text],
            "recoverable": [], "recipients": [], "attachments": [],
            "mbox": {"headers": {"Subject": [f"Mail {number}"], "Message-ID": [f"<{number}@example.com>"]},
                     "structure": "text/plain", "parts": [{"type": "text/plain", "text": text}],
                     "state": {"read": False}}, "knownFailures": [], **changes}


class RunTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        (self.root / "cli.py").write_text(textwrap.dedent(FAKE_CLI), "utf-8")
        (self.root / "validator.py").write_text(textwrap.dedent(FAKE_VALIDATOR), "utf-8")
        (self.root / "native").mkdir()
        self.environment = {}
        self.enterContext(mock.patch.dict(os.environ))
        # The real corpus has no hidden item, but the check must keep working.
        # The stand-in keeps no originals. test_originals.py checks them with the real tools.
        self.judge_originals = run.judge_originals
        self.enterContext(mock.patch.object(run, "judge_originals"))
        self.enterContext(mock.patch.object(run, "HIDDEN_ITEMS", {"Calendar/IPM.Configuration.CategoryList": {"0x7C08": 244}}))
        self.case("one", message(1, "First"), expectation(1, "First"))
        self.case("two", message(2, "Second"), expectation(2, "Second"))
        self.dump = {"schemaVersion": 1, "opened": True, "unverified": 0, "errors": [], "associatedMessages": [CATEGORIES],
                     "messages": [dumped(1, "First"), dumped(2, "Second")]}

    def case(self, name, original, expected):
        folder = self.root / "cases" / name
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "input.eml").write_bytes(original)
        (folder / "expected.json").write_text(json.dumps(expected), "utf-8")

    def run_it(self, *extra):
        self.environment["FAKE_DUMP"] = json.dumps(self.dump)
        os.environ.pop("MAIL2PST_FIDELITY_REQUIRED", None)  # The stand-in corpus has no real fixtures.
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

    def test_a_run_without_originals_fails(self):
        with mock.patch.object(run, "judge_originals", self.judge_originals):
            code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("one: originals.kept", text)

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
        with mock.patch.object(run, "REQUIRED_NATIVE", ()):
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
            1, "First", pst={"0x0037": {"value": "Mail 1", "pendingNative": True}},
            pendingActual={"pst.0x0037": "Mail 1"}))
        code, text = self.run_it()
        self.assertEqual(0, code, text)
        self.assertRegex(text, r"(?m)^  one: pst\.0x0037$")
        self.assertIn("pending-native:pst.0x0037", self.run_it("--mode", "release")[1])

    def test_a_pending_check_prints_both_values_and_fails_when_the_value_changes(self):
        self.case("one", message(1, "First"), expectation(
            1, "First", pst={"0x1090": {"value": 2, "pendingNative": True}}, pendingActual={"pst.0x1090": "absent"}))
        code, text = self.run_it()
        self.assertEqual(0, code, text)
        self.assertIn('one: pst.0x1090: expected 2, found "absent"', text)
        self.dump["messages"][0]["props"]["0x1090"] = 1
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("one: changed-pending:pst.0x1090: expected 2, found 1", text)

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
        self.dump["associatedMessages"] = [{**CATEGORIES, "notices": ["Missing Sub-Node Tree on message"]}]
        code, text = self.run_it()
        self.assertEqual(0, code, text)
        for notice in ("whole file", "the message has no recipient table", "Missing Sub-Node Tree on message"):
            self.assertIn(notice, text)
        self.assertNotIn("notice", self.run_it("--mode", "release")[1].lower().split("failed:")[1])

    def test_an_error_in_a_hidden_item_fails(self):
        self.dump["associatedMessages"] = [{**CATEGORIES, "error": "bad"}]
        self.dump["unverified"] = 1
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("run.hidden-item: Calendar/IPM.Configuration.CategoryList: bad", text)

    def test_hidden_items_must_be_exactly_the_expected_ones(self):
        extra = dict(CATEGORIES, **{"class": "IPM.Extra", "folder": ["Fidelity"]})
        for items in ([], [CATEGORIES, CATEGORIES], [CATEGORIES, extra]):
            self.dump["associatedMessages"] = items
            code, text = self.run_it()
            self.assertEqual(1, code)
            self.assertIn("run.hidden-items", text)
        self.dump["associatedMessages"] = [{**CATEGORIES, "props": {"0x1234": 1, **CATEGORIES["props"]}}]
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("0x1234 is not explained", text)
        self.assertNotIn("0x7C08", text)

    def test_unreadable_values_outside_the_checks_fail_in_both_modes(self):
        self.dump["messages"][0]["props"]["0x0E08"] = {"error": "bad"}  # A property that no check reads.
        self.dump["unverified"] = 1
        for mode in ("development", "release"):
            code, text = self.run_it("--mode", mode)
            self.assertEqual(1, code, text)
            self.assertIn("run.unreadable: message 1 (<1@example.com>): props.0x0E08: bad", text)

    def test_wrong_folder_fails(self):
        self.dump["messages"][1]["folder"] = ["Junk"]
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("two: pst.folder", text)
        self.assertNotIn("one: pst.folder", text)

    def test_wrong_order_fails_on_both_sides(self):
        self.dump["messages"].reverse()
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("run.order-pst", text)
        self.assertNotIn("run.order-mbox", text)
        self.dump["messages"].reverse()
        self.environment["FAKE_REVERSE"] = "1"
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("run.order-mbox", text)
        self.assertNotIn("run.order-pst", text)

    def test_an_export_that_is_not_complete_fails(self):
        for exit_code, done in (("3", {}), ("4", {}), ("4", {"outcome": "incomplete"}), ("0", {"outcome": "incomplete"}),
                                ("0", {"outcome": "complete-with-limitations"}), ("4", {"outcome": "complete"})):
            self.environment.update(FAKE_EXPORT_EXIT=exit_code, FAKE_EXPORT_DONE=json.dumps(done))
            code, text = self.run_it()
            self.assertEqual(1, code)
            self.assertIn(f"run.export-outcome: exit code {exit_code}", text)
        self.environment.update(FAKE_EXPORT_EXIT="0", FAKE_EXPORT_DONE=json.dumps({"outcome": "complete"}))
        self.assertEqual(0, self.run_it()[0])

    def test_the_exported_folder_keeps_its_name(self):
        self.environment["FAKE_FOLDER"] = "Other"
        code, text = self.run_it()
        self.assertEqual(1, code)
        self.assertIn("run.export-files", text)

    def test_the_export_is_a_profile_that_names_its_mail(self):
        for wrong in ({"FAKE_ROOT": "Mail"}, {"FAKE_PREFS": "Mail/Other"}):
            with self.subTest(wrong):
                self.environment.update(FAKE_ROOT="Mail/ContinuMail", FAKE_PREFS="Mail/ContinuMail")
                self.environment.update(wrong)
                code, text = self.run_it()
                self.assertEqual(1, code)
                self.assertIn("run.export-profile", text)

    def test_an_incomplete_expectation_is_refused(self):
        for key in ("recipients", "visible", "class"):
            expected = expectation(1, "First")
            del expected[key]
            self.case("one", message(1, "First"), expected)
            code, text = self.run_it()
            self.assertEqual(2, code)
            self.assertIn(f"one: the expectation does not state {key}", text)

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
        expected = expectation(1, "", visible=[])
        expected["mbox"].update(structure="application/octet-stream",
                                parts=[{"type": "application/octet-stream", "name": "a", "sha256": attachment["sha256"]}])
        self.case("one", original, expected)
        self.dump["messages"][0]["attachments"] = [attachment, attachment]
        self.run_it()
        metrics = json.loads((self.root / "out" / "metrics.json").read_text("utf-8"))
        self.assertEqual(1, metrics["unexpectedDuplicatePayloads"])
        self.assertEqual({"source": 1, "pst": 2}, metrics["attachmentOccurrences"])
        self.assertGreater(metrics["inputBytes"], 0)
        self.assertGreater(metrics["peakMemoryBytes"]["convert"], 0)
        self.assertGreater(metrics["peakTemporaryDiskBytes"], 0)

    def native(self, name, source, content, messages, **changes):
        folder = self.root / "native" / name
        folder.mkdir(exist_ok=True)
        (folder / source).write_bytes(content)
        fixture = {"description": "x", "folder": "Fidelity", "hiddenItems": {}, "messages": messages, **changes}
        (folder / "expected.json").write_text(json.dumps(fixture), "utf-8")

    def run_native(self, *extra):
        """Only what the native fixture says. The synthetic case uses the same dump and passes or not on its own."""
        code, text = self.run_it("--case", "one", *extra)
        return code, [line for line in text.splitlines() if "native/" in line and "messages," not in line], text

    def test_thunderbird_mbox_fixture(self):
        self.native("tb", "input.mbox", b"From - x\r\n" + message(1, "First") + b"\r\n",
                    [expectation(1, "First", match={"messageId": "<1@example.com>"})],
                    hiddenItems=run.HIDDEN_ITEMS)
        self.dump["messages"].pop()
        code, _, text = self.run_native("--verbose")
        self.assertEqual(0, code, text)
        self.assertIn("native/tb[0]", text)

    def test_outlook_pst_fixture_is_exported_and_converted_back(self):
        content = b"From - x\r\n" + message(1, "First") + b"\r\n"
        self.native("ol", "input.pst", content, [expectation(1, "First", match={"messageId": "<1@example.com>"})],
                    hiddenItems=run.HIDDEN_ITEMS)
        self.dump["messages"].pop()
        code, _, text = self.run_native()
        self.assertEqual(0, code, text)
        self.environment["FAKE_REPLACE"] = "Mail 1|Mail"
        self.assertIn("  native/ol[0]: mbox.header[subject]", self.run_native()[1])

    def test_outlook_fixture_made_from_a_case(self):
        """The case is the original, and what Outlook changed is listed with the value it stored."""
        content = b"From - x\r\n" + message(1, "First").replace(b"Mail 1", b"Post 1") + b"\r\n"
        self.dump["messages"] = [dumped(1, "First", **{"0x0037": "Post 1"})]
        changes = [{"check": check, "value": value, "reason": "Outlook renamed it"} for check, value in
                   (("pst.0x0037", "Post 1"), ("mbox.header[subject]", ["Post 1"]))]
        for listed, failed in ((changes, []), (changes[:1], ["mbox.header[subject]"]),
                               (changes + [{"check": "pst.class", "value": "IPM.Note", "reason": "x"}],
                                ["unused-change:pst.class"])):
            self.native("ol", "input.pst", content, [{"case": "one", "outcome": "complete", "outlookChange": listed}],
                        hiddenItems=run.HIDDEN_ITEMS)
            self.assertEqual([f"  native/ol/one: {name}" for name in failed], self.run_native()[1])

    def test_outlook_fixture_with_an_unknown_case_or_key_is_an_error(self):
        for stated in ({"case": "nine", "outcome": "complete"}, {"case": "one"},
                       {"case": "one", "outcome": "complete", "note": "x"}):
            self.native("ol", "input.pst", b"", [stated])
            self.assertEqual(2, self.run_it()[0], stated)

    def test_thunderbird_index_is_given_to_the_converter(self):
        content = b"From - x\r\n" + message(1, "First") + b"\r\n"
        self.native("tb", "input.mbox", content, [expectation(1, "First", match={"messageId": "<1@example.com>"})])
        (self.root / "native" / "tb" / "input.msf").write_bytes(b"index")
        with mock.patch.object(run.Pipeline, "convert", autospec=True, side_effect=run.Pipeline.convert) as convert:
            self.run_native()
        mbox, index = convert.call_args.args[1:]
        self.assertEqual(("Fidelity", "Fidelity.msf"), (mbox.name, Path(index).name))

    def test_thunderbird_fixture_is_also_exported_again(self):
        content = b"From - x\r\n" + message(1, "First") + b"\r\n"
        self.native("tb", "input.mbox", content, [expectation(1, "First", match={"messageId": "<1@example.com>"})],
                    hiddenItems=run.HIDDEN_ITEMS)
        self.dump["messages"].pop()
        self.environment["FAKE_REPLACE"] = "First|Fir"
        self.assertEqual(["  native/tb[0]: mbox.parts[0].content"],
                         [line.partition(": expected")[0] for line in self.run_native()[1]])

    def test_mail_deleted_in_thunderbird_must_stay_away(self):
        content = b"".join(b"From - x\r\n" + message(i, t) + b"\r\n" for i, t in ((1, "First"), (2, "Second")))
        gone = {"description": "x", "outcome": "complete", "deleted": True,
                "match": {"messageId": "<2@example.com>", "subject": "Mail 2"}}
        self.native("tb", "input.mbox", content, [expectation(1, "First", match={"messageId": "<1@example.com>"}), gone],
                    hiddenItems=run.HIDDEN_ITEMS)
        self.assertEqual(["  native/tb[1]: pst.message", "  native/tb[1]: mbox.message"],
                         [line.partition(": expected")[0] for line in self.run_native()[1]])

    def test_native_message_outcomes_are_checked_one_by_one(self):
        content = b"".join(b"From - x\r\n" + message(i, t) + b"\r\n" for i, t in ((1, "First"), (2, "Second")))
        self.native("tb", "input.mbox", content, [
            expectation(1, "First", match={"messageId": "<1@example.com>"}, outcome="incomplete"),
            expectation(2, "Second", match={"messageId": "<2@example.com>"})])
        self.environment.update(FAKE_DONE=json.dumps({"outcome": "incomplete"}), FAKE_EXIT="4")
        for number, failed in ((1, []), (2, ["  native/tb[0]: outcome", "  native/tb[1]: outcome"])):
            self.environment["FAKE_REPORT"] = json.dumps(
                {"issues": [{"code": "x", "origin": "Converter", "itemReference": f"message {number}"}]})
            self.assertEqual(failed, [line for line in self.run_native()[1] if "outcome" in line])

    def test_settings_of_a_hidden_item_must_be_there_with_their_size(self):
        self.assertEqual(0, self.run_it()[0])
        for value in ({"sha256": "0" * 64, "size": 0}, {"sha256": "0" * 64, "size": 243}, None):
            self.dump["associatedMessages"] = [{**CATEGORIES, "props": {} if value is None else {"0x7C08": value}}]
            code, text = self.run_it()
            self.assertEqual(1, code)
            self.assertIn("run.hidden-item: Calendar/IPM.Configuration.CategoryList: 0x7C08", text)

    def test_the_named_native_fixtures_are_required_in_ci_and_for_a_release(self):
        content = b"From - x\r\n" + message(1, "First") + b"\r\n"
        names = ("outlook-eml", "thunderbird-index-appended", "thunderbird-index-rewritten")
        self.assertEqual(names, run.REQUIRED_NATIVE)
        for name in names[:2]:
            self.native(name, "input.mbox", content, [expectation(1, "First", match={"messageId": "<1@example.com>"})])
        self.assertIn("run.native: a release needs thunderbird-index-rewritten", self.run_it("--mode", "release")[1])
        self.environment["MAIL2PST_FIDELITY_REQUIRED"] = "1"
        code, text = self.run_it()
        self.assertEqual(2, code)
        self.assertIn("needs the native fixtures thunderbird-index-rewritten", text)

    def test_boundaries_that_the_export_invents_are_numbered(self):
        def mail(first, second):
            return (f'Content-Type: multipart/mixed;\r\n boundary="{first}"\r\n\r\n--{first}\r\n'
                    f'Content-Type: multipart/mixed; boundary="{second}"\r\n\r\n--{second}\r\n\r\nx\r\n'
                    f'--{second}--\r\n--{first}--\r\n').encode()
        one, two = mail("=-1bnVD7NTjPt2onpbe+U4GQ==", "=-Mq3h+/=="), mail("=-dAzP+QvwNpwpurxdbJD44Q==", "=-yjf2UZ==")
        self.assertEqual(run.fixed_boundaries(one), run.fixed_boundaries(two))
        self.assertEqual(mail("=-" + "1".zfill(24), "=-" + "2".zfill(8)), run.fixed_boundaries(one))
        self.assertEqual(len(one), len(run.fixed_boundaries(one)))
        own = mail("b1", "b2")
        self.assertEqual(own, run.fixed_boundaries(own))

    def test_the_export_is_judged_before_its_boundaries_are_replaced(self):
        content = b"From - x\r\n" + message(1, "First").replace(
            b"\r\n\r\n", b'\r\nContent-Type: text/plain; boundary="=-aB3/"\r\n\r\n') + b"\r\n"
        self.native("ol", "input.pst", content, [expectation(1, "First", match={"messageId": "<1@example.com>"})],
                    hiddenItems=run.HIDDEN_ITEMS)
        seen, convert, add = [], run.Pipeline.convert, run.Judge.add_mbox
        with mock.patch.object(run.Pipeline, "convert", autospec=True,
                               side_effect=lambda s, m, *a: (seen.append(Path(m).read_bytes()), convert(s, m, *a))[1]), \
                mock.patch.object(run.Judge, "add_mbox", autospec=True,
                                  side_effect=lambda s, c, m: (seen.append(b"".join(m or [])), add(s, c, m))[1]):
            self.run_native()
        self.assertIn(b"=-aB3/", seen[-2])
        self.assertIn(b"=-0001", seen[-1])

    def test_native_fixture_without_input_is_an_error(self):
        (self.root / "native" / "broken").mkdir()
        self.assertEqual(2, self.run_it()[0])

    def test_native_fixture_must_state_the_same_facts_as_a_case(self):
        complete = expectation(1, "First", match={"messageId": "<1@example.com>"})
        for key in ("recipients", "outcome", "mbox"):
            self.native("tb", "input.mbox", b"From - x\r\n\r\n", [{k: v for k, v in complete.items() if k != key}])
            code, text = self.run_it()
            self.assertEqual(2, code)
            self.assertIn(f"native/tb[0]: the expectation does not state {key}", text)
        self.native("tb", "input.mbox", b"From - x\r\n\r\n", [])
        self.assertIn("does not state any message", self.run_it()[1])
        path = self.root / "native" / "tb" / "expected.json"
        for key in ("folder", "hiddenItems"):
            self.native("tb", "input.mbox", b"From - x\r\n\r\n", [complete])
            path.write_text(json.dumps({k: v for k, v in json.loads(path.read_text("utf-8")).items() if k != key}))
            self.assertIn(f"native/tb does not state {key}", self.run_it()[1])


class NativeOutcome(unittest.TestCase):
    def test_known_export_is_exact_and_still_blocks_release(self):
        issues = [{"origin": "converter", "code": "header-omitted", "count": 1}]
        terminal = {"type": "incomplete", "outcome": "incomplete", "issues": issues, "skipped": 0}
        failed = run.Run(4, [terminal], {}, "", 0, 0)
        expected = {"knownFailures": [{"check": "export.outcome", "finding": "FID-108", "stage": "1A",
            "expected": {"exit": 0, "type": "done", "outcome": "complete", "issues": [], "skipped": 0},
            "actual": dict(terminal, exit=4)}]}
        for mode, result, errors in [
                ("development", failed, False), ("release", failed, True),
                ("development", failed._replace(exit=3), True),
                ("development", failed._replace(events=[dict(terminal, issues=issues * 2)]), True),
                ("development", failed._replace(events=[dict(terminal, skipped=1)]), True),
                ("development", failed._replace(exit=0, events=[{"type": "done", "outcome": "complete",
                                                               "issues": [], "skipped": 0}]), True)]:
            judge = run.Judge(mode, False)
            judge.read_export(result, {}, "Inbox", run.Case("fixture", None, expected, None))
            self.assertEqual(errors, bool(judge.failures), judge.failures)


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
