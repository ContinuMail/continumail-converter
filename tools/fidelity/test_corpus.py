# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""The corpus must agree with itself, and with a second mail parser (Python's own email package)."""

import email
import email.utils
import hashlib
import json
import os
import re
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
address-group latin1-body zero-byte-attachment list-footer draft text-attachment-csv text-attachment-txt
text-attachment-html""".split()
# Python's parser treats this one differently: it reports the defect and keeps no parts.
OTHER_READING = {"broken-boundary"}


class Corpus(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.cases = run.load_cases(HERE / "cases", None)

    def test_size_and_required_cases(self):
        names = {case.name for case in self.cases}
        self.assertEqual(set(), set(REQUIRED) - names)
        self.assertGreaterEqual(len(names), 60)

    def test_the_native_fixtures_are_there(self):
        fixtures = {source.parent.name: (source.name, len(members))
                    for source, _, members in run.load_native(run.NATIVE, self.cases)}
        self.assertEqual({"outlook-eml": ("input.pst", 78), "thunderbird-index-appended": ("input.mbox", 5),
                          "thunderbird-index-rewritten": ("input.mbox", 5)}, fixtures)
        for name in run.REQUIRED_NATIVE[1:]:
            self.assertTrue((run.NATIVE / name / "input.msf").is_file(), name)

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
                self.assertEqual(wanted, set(case.expected) - {"native", "pendingActual"})
                self.assertEqual({"headers", "structure", "parts", "state"}, set(case.expected["mbox"]) - {"protected"})
                self.assertTrue(case.expected["description"])

    def test_every_case_states_the_same_core_facts(self):
        def check(expected, name):
            pst = {key: value for key, value in expected["pst"].items()}
            self.assertEqual([], [key for key in compare.CORE_PROPERTIES if key not in pst], name)
            self.assertEqual(compare.CORE_MASK, pst["0x0E07"]["mask"] & compare.CORE_MASK, name)
            for i, entry in enumerate(compare._pending(expected["attachments"])[0]):
                wanted = {"name", "flags", "hidden"} if "message" in entry else {*compare.CORE_ATTACHMENT, "sha256"}
                self.assertEqual(set(), wanted - set(entry), f"{name} attachment {i}")
                if "message" in entry:
                    check(entry["message"], f"{name} attachment {i}")
        for case in self.cases:
            check(case.expected, case.name)

    def test_expected_pst_values_agree_with_a_second_parser(self):
        """The values are read again here with Python's email package. An exception needs its reason."""
        exceptions = {("draft", "0x0039"): "an unsent draft has no sent time",
                      ("draft", "0x0E06"): "an unsent draft was never received"}
        for case in self.cases:
            message, pst = email.message_from_bytes(case.original), case.expected["pst"]

            def value(name):
                text = message[name]
                return None if text is None else compare.decode_words(re.sub(r"\r\n[ \t]", " ", text))

            def when(text):
                parsed = email.utils.parsedate_to_datetime(re.sub(r"\(.*\)", "", text).strip())
                return str(compare.filetime(parsed.timestamp()))
            author = email.utils.getaddresses([value("From")])[0] if value("From") else ("absent", "absent")
            sender = email.utils.parseaddr(value("Sender")) if value("Sender") else author
            sent = when(message["Date"]) if message["Date"] else "absent"
            received = message.get_all("Received")
            read = int(message["X-Mozilla-Status"] or "0", 16) & 1
            found = {"0x0037": value("Subject") or "", "0x1035": value("Message-ID") or "absent",
                     "0x0042": author[0], "0x0065": author[1], "0x0C1A": sender[0], "0x0C1F": sender[1],
                     "0x0039": sent, "0x0E06": when(received[0].rsplit(";", 1)[1]) if received else sent}
            with self.subTest(case.name):
                for key, wanted in found.items():
                    if (case.name, key) not in exceptions:
                        self.assertEqual(wanted, compare._pending(pst[key])[0], key)
                self.assertEqual(read, pst["0x0E07"]["value"] & 1)
                stored = pst["0x007D"]
                self.assertEqual(compare.headers_hash(case.original) if message.keys() else "absent",
                                 stored["headersSha256"] if isinstance(stored, dict) else stored)
                self.assertEqual(2 if message["Importance"] else 1, pst["0x0017"])
                self.assertEqual(2 if message["Sensitivity"] else "absent", pst["0x0036"])

    def test_every_pending_check_fails_when_its_value_changes(self):
        entries = [(case, name, value) for case in self.cases
                   for name, value in case.expected.get("pendingActual", {}).items()]
        # At times nothing is pending. The rule must hold then as well.
        entries.append((self.cases[0], "pst.0x0037", "Mail 1"))
        for case, name, value in entries:
            with self.subTest(case.name, check=name):
                changed = compare.Check(name, "pending", None, ["other", value])
                self.assertEqual(["changed-pending:" + name],
                                 compare.judge([changed], [], "development", None, {name: value}).errors)

    def test_every_known_failure_fails_when_it_changes_or_disappears(self):
        entries = [(case, entry) for case in self.cases for entry in case.expected["knownFailures"]]
        # At times no failure is known. The rule must hold then as well.
        entries.append((self.cases[0], {"id": "FID-000", "check": "pst.0x0037", "expected": "Mail 1", "actual": "Mail 2"}))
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

    def test_the_signed_mail_in_a_pst_is_the_mail_itself(self):
        found = 0
        for case in self.cases:
            for entry in case.expected.get("attachments", []):
                if isinstance(entry, dict) and entry.get("mimeType") == "multipart/signed":
                    mail = case.original[case.original.index(b"MIME-Version: 1.0"):]
                    self.assertEqual(entry["sha256"], hashlib.sha256(mail).hexdigest(), case.name)
                    found += 1
        self.assertEqual(2, found)

    def test_no_private_key_is_committed(self):
        for path in HERE.rglob("*"):
            if path.is_file() and path.suffix not in (".py", ".pyc"):
                self.assertNotIn(b"PRIVATE KEY", path.read_bytes(), path.name)


if __name__ == "__main__":
    unittest.main()
