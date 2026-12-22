# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""The corpus must agree with itself, and with a second mail parser (Python's own email package)."""

import email
import hashlib
import json
import os
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import compare
import run

REQUIRED = """headers mixed-text mixed-html text-image-text bounce forward-unmarked forward-marked meeting-request
multi-from sender-differs in-reply-to-two subject-400 subject-emoji-252 subject-whitespace no-date replied-no-time
offset-date empty-html importance-high sensitivity-private star tag-named-star smime-signed pgp-signed pgp-encrypted
address-group latin1-body zero-byte-attachment list-footer draft""".split()
# Python's parser treats this one differently: it reports the defect and keeps no parts.
OTHER_READING = {"broken-boundary"}


class Corpus(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.cases = run.load_cases(HERE / "cases", None)

    def test_size_and_required_cases(self):
        names = {case.name for case in self.cases}
        self.assertEqual(set(), set(REQUIRED) - names)
        self.assertTrue(60 <= len(names) <= 80, len(names))

    def test_every_original_meets_its_own_expectation(self):
        for case in self.cases:
            with self.subTest(case.name):
                self.assertEqual([], compare.compare_mbox(case.original, case.original,
                                                          {**case.expected, "knownFailures": []}))

    def test_every_expectation_covers_all_areas(self):
        wanted = {"description", "outcome", "class", "pst", "visible", "recoverable", "recipients", "attachments",
                  "mbox", "knownFailures"}
        for case in self.cases:
            with self.subTest(case.name):
                self.assertEqual(wanted, set(case.expected) - {"native"})
                self.assertEqual({"headers", "structure", "parts", "state"}, set(case.expected["mbox"]) - {"protected"})
                self.assertTrue(case.expected["description"])

    def test_every_known_failure_fails_when_it_changes_or_disappears(self):
        entries = [(case, entry) for case in self.cases for entry in case.expected["knownFailures"]]
        self.assertTrue(entries)
        for case, entry in entries:
            with self.subTest(case.name, check=entry["check"]):
                name = entry["check"]
                worse = compare.Check(name, "fail", entry["expected"], ["worse", entry["actual"]])
                self.assertEqual(["changed:" + name], compare.judge([worse], [entry]).errors)
                self.assertEqual(["fixed:" + name], compare.judge([compare.Check(name, "pass")], [entry]).errors)
                self.assertEqual(["not-run:" + name], compare.judge([], [entry]).errors)

    def test_no_expectation_passes_on_a_wrong_message(self):
        blank = {"class": "IPM.Note", "props": {}, "recipients": [], "attachments": []}
        for case in self.cases:
            expected = {**case.expected, "knownFailures": []}
            with self.subTest(case.name):
                self.assertTrue(compare.compare_mbox(case.original, b"Subject: Stranger\r\n\r\nHello\r\n", expected))
                if case.name != "empty-message":  # Nothing is exactly what that one should become.
                    self.assertTrue(compare.compare_pst(blank, expected))

    def test_the_mbox_gives_back_every_original(self):
        originals = [case.original for case in self.cases]
        self.assertEqual(originals, compare.split_mbox(compare.join_mbox(originals)))

    def test_every_message_can_be_matched_to_its_case(self):
        found = [run.mbox_key(case.original) for case in self.cases]
        self.assertEqual({i: i for i in range(len(found))}, run.match([case.key for case in self.cases], found))

    def test_a_second_parser_reads_the_same_parts(self):
        for case in self.cases:
            if case.name in OTHER_READING:
                continue
            with self.subTest(case.name):
                theirs = self._leaves(email.message_from_bytes(case.original))
                self.assertEqual(theirs, self._own(compare.Entity(case.original)))

    def _leaves(self, message):
        if message.get_content_type() == "message/delivery-status" or \
                message.get_content_type() == "message/disposition-notification" or \
                message.get_content_type() == "text/rfc822-headers":
            return [(message.get_content_type(), message.get_filename())]
        if message.is_multipart():
            head = [("message/rfc822", message.get_filename())] if message.get_content_type() == "message/rfc822" else []
            return head + [leaf for part in message.get_payload() for leaf in self._leaves(part)]
        data = message.get_payload(decode=True).rstrip(b"\r\n")
        return [(message.get_content_type(), message.get_filename(), hashlib.sha256(data).hexdigest())]

    def _own(self, entity):
        out = []
        for leaf in entity.leaves():
            if leaf.message:
                out += [(leaf.type, leaf.name), *self._own(leaf.message)]
            elif leaf.type in ("message/delivery-status", "message/disposition-notification", "text/rfc822-headers"):
                out.append((leaf.type, leaf.name))
            else:
                out.append((leaf.type, leaf.name, hashlib.sha256(leaf.decoded()[0].rstrip(b"\r\n")).hexdigest()))
        return out

    def test_git_keeps_every_byte(self):
        for case in self.cases:
            with self.subTest(case.name):
                self.assertNotRegex(case.original, rb"(?<!\r)\n", "a line lost its CR")

    def test_no_private_key_is_committed(self):
        for path in HERE.rglob("*"):
            if path.is_file() and path.suffix not in (".py", ".pyc"):
                self.assertNotIn(b"PRIVATE KEY", path.read_bytes(), path.name)


if __name__ == "__main__":
    unittest.main()
