# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests for the comparison itself: every kind of loss is seen, every ignored difference has a rule."""

import base64
import copy
import hashlib
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import compare
from compare import compare_mbox, compare_pst


def sha(data):
    return hashlib.sha256(data).hexdigest()


def eml(text):
    return text.replace("\n", "\r\n").encode("utf-8")


HEAD = """From: Anna Example <anna@example.com>
To: Bo Example <bo@example.org>
Subject: Two texts
Message-ID: <two@example.com>
MIME-Version: 1.0
"""


def mixed(*parts, boundary="b1", head=HEAD):
    body = "".join(f"--{boundary}\n{part}\n" for part in parts)
    return eml(f'{head}Content-Type: multipart/mixed; boundary="{boundary}"\n\n{body}--{boundary}--\n')


FIRST = "Content-Type: text/plain; charset=utf-8\n\nPlease pay 1,250.00"
SECOND = "Content-Type: text/plain; charset=utf-8\n\nSecond text"
FILE = ("Content-Type: application/octet-stream; name=a.bin\n"
        "Content-Disposition: attachment; filename=a.bin\n"
        "Content-Transfer-Encoding: base64\n\nAAECAw==")
TWO_TEXTS = mixed(FIRST, SECOND)
WITH_FILE = mixed(FIRST, FILE)


def known(check, expected, actual):
    return {"check": check, "expected": expected, "actual": actual, "finding": "FID-011", "stage": "1A"}


class MboxComparison(unittest.TestCase):
    def test_identical_messages_are_equal(self):
        self.assertEqual([], compare_mbox(TWO_TEXTS, TWO_TEXTS, {}))

    def test_missing_second_text_part_is_reported(self):
        self.assertEqual(["mbox.structure", "mbox.parts[1].content"],
                         compare_mbox(TWO_TEXTS, mixed(FIRST), {}))

    def test_extra_attachment_is_reported(self):
        self.assertEqual(["mbox.structure", "mbox.parts[1].content"], compare_mbox(mixed(FIRST), WITH_FILE, {}))

    def test_changed_byte_in_attachment_is_reported(self):
        self.assertEqual(["mbox.parts[1].content"],
                         compare_mbox(WITH_FILE, WITH_FILE.replace(b"AAECAw==", b"AAECBA=="), {}))

    def test_changed_character_in_text_is_reported(self):
        self.assertEqual(["mbox.parts[0].content"],
                         compare_mbox(WITH_FILE, WITH_FILE.replace(b"1,250.00", b"1,250"), {}))

    def test_boundary_and_transfer_encoding_changes_are_equal(self):
        encoded = FIRST.replace("\n\nPlease pay 1,250.00",
                                "\nContent-Transfer-Encoding: base64\n\n"
                                + base64.b64encode(b"Please pay 1,250.00").decode())
        self.assertEqual([], compare_mbox(TWO_TEXTS, mixed(encoded, SECOND, boundary="other"), {}))

    def test_known_failure_with_exact_value_is_accepted(self):
        expected = {"knownFailures": [known("mbox.header[subject]", ["Two texts"], ["Two"])]}
        self.assertEqual([], compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Two texts", b"Two"), expected))

    def test_known_failure_that_passes_is_an_error(self):
        expected = {"knownFailures": [known("mbox.header[subject]", ["Two texts"], ["Two"])]}
        self.assertEqual(["fixed:mbox.header[subject]"], compare_mbox(TWO_TEXTS, TWO_TEXTS, expected))

    def test_known_failure_with_different_wrong_value_is_an_error(self):
        expected = {"knownFailures": [known("mbox.header[subject]", ["Two texts"], ["Two"])]}
        self.assertEqual(["changed:mbox.header[subject]"],
                         compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Two texts", b"T"), expected))

    def test_known_failure_with_wrong_expected_value_is_an_error(self):
        expected = {"knownFailures": [known("mbox.header[subject]", ["Something"], ["Two"])]}
        self.assertEqual(["changed:mbox.header[subject]"],
                         compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Two texts", b"Two"), expected))

    def test_known_failure_for_a_check_that_never_ran_is_an_error(self):
        expected = {"knownFailures": [known("mbox.header[nothing]", ["a"], ["b"])]}
        self.assertEqual(["not-run:mbox.header[nothing]"], compare_mbox(TWO_TEXTS, TWO_TEXTS, expected))

    def test_known_failure_accepts_a_hash_of_the_value(self):
        wrong = compare.value_hash(["Two"])
        right = compare.value_hash(["Two texts"])
        expected = {"knownFailures": [known("mbox.header[subject]", {"valueSha256": right}, {"valueSha256": wrong})]}
        self.assertEqual([], compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Two texts", b"Two"), expected))
        self.assertEqual(["changed:mbox.header[subject]"],
                         compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Two texts", b"T"), expected))

    def test_reader_error_is_unverified_not_equal(self):
        broken = WITH_FILE.replace(b"AAECAw==", b"AAECAw=!")
        self.assertEqual(["unverified:mbox.parts[1].content"], compare_mbox(WITH_FILE, broken, {}))

    def test_known_failure_cannot_excuse_an_unverified_check(self):
        broken = WITH_FILE.replace(b"AAECAw==", b"AAECAw=!")
        expected = {"knownFailures": [known("mbox.parts[1].content", sha(b"\0\1\2\3"), None)]}
        self.assertEqual(["unverified:mbox.parts[1].content"], compare_mbox(WITH_FILE, broken, expected))

    def test_release_mode_rejects_known_failures(self):
        expected = {"knownFailures": [known("mbox.header[subject]", ["Two texts"], ["Two"])]}
        self.assertEqual(["known:mbox.header[subject]"],
                         compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Two texts", b"Two"), expected, "release"))

    def test_unlisted_failure_is_an_error(self):
        expected = {"knownFailures": [known("mbox.header[subject]", ["Two texts"], ["Two"])]}
        result = TWO_TEXTS.replace(b"Two texts", b"Two").replace(b"Bo Example", b"B Example")
        self.assertEqual(["mbox.header[to]"], compare_mbox(TWO_TEXTS, result, expected))

    def test_missing_message_is_one_failure(self):
        self.assertEqual(["mbox.message"], compare_mbox(TWO_TEXTS, None, {}))

    def test_added_header_is_reported(self):
        self.assertEqual(["mbox.header[date]"],
                         compare_mbox(TWO_TEXTS, b"Date: Thu, 01 Jan 1970 00:00:00 +0000\r\n" + TWO_TEXTS, {}))

    def test_lost_repeat_and_order_of_headers_are_reported(self):
        original = b"Received: from a\r\nReceived: from b\r\n" + TWO_TEXTS
        self.assertIn("mbox.header[received]",
                      compare_mbox(original, original.replace(b"Received: from b\r\n", b""), {}))
        self.assertEqual(["mbox.header[received]"],
                         compare_mbox(original, b"Received: from b\r\nReceived: from a\r\n" + TWO_TEXTS, {}))
        self.assertEqual(["mbox.header-order"],
                         compare_mbox(original, TWO_TEXTS.replace(
                             b"To: ", b"Received: from a\r\nReceived: from b\r\nTo: "), {}))

    def test_flattened_structure_is_reported(self):
        related = WITH_FILE.replace(b"multipart/mixed", b"multipart/related")
        self.assertEqual(["mbox.structure"], compare_mbox(related, WITH_FILE, {}))

    def test_changed_filename_disposition_and_parameter_are_reported(self):
        self.assertEqual(["mbox.parts[1].name"],
                         compare_mbox(WITH_FILE, WITH_FILE.replace(b"a.bin", b"b.bin"), {}))
        self.assertEqual(["mbox.parts[1].disposition"],
                         compare_mbox(WITH_FILE, WITH_FILE.replace(b": attachment", b": inline"), {}))
        flowed = WITH_FILE.replace(b"charset=utf-8", b"charset=utf-8; format=flowed")
        self.assertEqual(["mbox.parts[0].parameters"], compare_mbox(flowed, WITH_FILE, {}))

    def test_changed_content_id_is_reported(self):
        original = WITH_FILE.replace(b"Content-Disposition", b"Content-ID: <x@example.com>\r\nContent-Disposition")
        self.assertEqual(["mbox.parts[1].header[content-id]"], compare_mbox(original, WITH_FILE, {}))

    def test_text_outside_the_parts_is_reported(self):
        self.assertEqual(["mbox.outside-parts"], compare_mbox(TWO_TEXTS + b"Trailing note\r\n", TWO_TEXTS, {}))

    def test_attached_mail_is_compared_inside(self):
        inner = "Content-Type: message/rfc822\n\nFrom: c@example.com\nSubject: Inner\n\nInner text"
        original = mixed(FIRST, inner)
        self.assertEqual([], compare_mbox(original, original, {}))
        self.assertEqual(["mbox.parts[1].message.header[subject]"],
                         compare_mbox(original, original.replace(b"Subject: Inner", b"Subject: Other"), {}))
        self.assertEqual(["mbox.parts[1].message.parts[0].content"],
                         compare_mbox(original, original.replace(b"Inner text", b"Inner tekst"), {}))

    def test_protected_bytes_must_be_exact(self):
        original = TWO_TEXTS.replace(b"multipart/mixed", b"multipart/signed")
        expected = {"mbox": {"protected": [{"part": "1", "sha256": sha(FIRST.replace("\n", "\r\n").encode())}]}}
        self.assertEqual([], compare_mbox(original, original, expected))
        self.assertEqual(["mbox.protected[1]"],
                         compare_mbox(original, original.replace(b"charset=utf-8\r\n\r\nPlease",
                                                                 b"charset=UTF-8\r\n\r\nPlease"), expected))

    def test_protected_part_that_is_gone_is_a_failure(self):
        expected = {"mbox": {"protected": [{"part": "2", "sha256": sha(SECOND.replace("\n", "\r\n").encode())}]}}
        self.assertIn("mbox.protected[2]", compare_mbox(TWO_TEXTS, mixed(FIRST), expected))

    def test_protected_headers_are_compared_unfolded_but_not_decoded(self):
        original = b"DKIM-Signature: v=1;\r\n b=abc\r\n" + TWO_TEXTS
        self.assertEqual(["mbox.header[dkim-signature]"],
                         compare_mbox(original, original.replace(b"b=abc", b"b=abd"), {}))

    def test_state_is_compared(self):
        original = b"X-Mozilla-Status: 0001\r\nX-Mozilla-Keys: work\r\n" + TWO_TEXTS
        state = {"mbox": {"state": {"read": True, "starred": False, "keywords": ["work"]}}}
        self.assertEqual([], compare_mbox(original, original, state))
        changed = b"X-Mozilla-Status: 0004\r\n" + TWO_TEXTS
        self.assertEqual(["mbox.state.read", "mbox.state.starred", "mbox.state.keywords"],
                         compare_mbox(original, changed, state))
        self.assertEqual(["mbox.state.read", "mbox.state.keywords"],
                         compare_mbox(original, TWO_TEXTS, state))

    def test_expectation_that_contradicts_the_original_is_an_error(self):
        expected = {"mbox": {"headers": {"Subject": ["Three texts"]},
                             "parts": [{"type": "text/plain", "sha256": sha(b"x")}]}}
        found = compare_mbox(TWO_TEXTS, TWO_TEXTS, expected)
        self.assertIn("corpus:mbox.header[subject]", found)
        self.assertIn("corpus:mbox.parts", found)

    def test_state_expectation_that_contradicts_the_original_is_an_error(self):
        original = b"X-Mozilla-Status: 0001\r\n" + TWO_TEXTS
        found = compare_mbox(original, original, {"mbox": {"state": {"read": False}}})
        self.assertEqual(["corpus:mbox.state.read", "mbox.state.read"], found)

    def test_changed_container_parameter_is_reported(self):
        original = TWO_TEXTS.replace(b"multipart/mixed;", b"multipart/mixed; report-type=x;")
        self.assertEqual(["mbox.containers"], compare_mbox(original, TWO_TEXTS, {}))

    def test_hand_written_expectation_works_without_an_original(self):
        expected = {"mbox": {"headers": {"Subject": ["Two texts"], "Date": "absent"},
                             "parts": [{"type": "text/plain", "sha256": sha(b"Please pay 1,250.00")},
                                       {"type": "text/plain", "sha256": sha(b"Second text")}]}}
        self.assertEqual([], compare_mbox(None, TWO_TEXTS, expected))
        self.assertEqual(["mbox.parts[1].content"],
                         compare_mbox(None, TWO_TEXTS.replace(b"Second", b"2nd"), expected))

    def test_damaged_part_is_judged_by_what_is_recoverable(self):
        original = WITH_FILE.replace(b"AAECAw==", b"AA*ECAw==")
        parts = [{"type": "text/plain", "sha256": sha(b"Please pay 1,250.00")},
                 {"type": "application/octet-stream", "sha256": sha(b"\0\1\2\3"), "damaged": True}]
        expected = {"mbox": {"parts": parts}}
        self.assertEqual([], compare_mbox(original, original, expected))
        self.assertEqual([], compare_mbox(original, WITH_FILE, expected))
        self.assertEqual(["mbox.parts[1].content"],
                         compare_mbox(original, WITH_FILE.replace(b"AAECAw==", b"AAEC"), expected))


class Rules(unittest.TestCase):
    """One test per rule that ignores a difference, with what it must still see."""

    def test_every_rule_is_named_and_tested(self):
        tested = {name[len("test_rule_"):] for name in dir(self) if name.startswith("test_rule_")}
        self.assertEqual(tested, {rule.replace("-", "_") for rule in compare.RULES})

    def test_rule_header_name_case(self):
        self.assertEqual([], compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Message-ID", b"Message-Id"), {}))

    def test_rule_header_folding(self):
        folded = TWO_TEXTS.replace(b"Two texts", b"Two\r\n\ttexts")
        self.assertEqual([], compare_mbox(TWO_TEXTS, folded, {}))
        self.assertEqual(["mbox.header[subject]"],
                         compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Two texts", b"Two  texts"), {}))
        self.assertEqual(["mbox.header[subject]"],
                         compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Two texts", b"Two texts "), {}))

    def test_rule_encoded_words(self):
        encoded = TWO_TEXTS.replace(b"Two texts", b"=?utf-8?Q?Two_?= =?iso-8859-1?B?dGV4dHM=?=")
        self.assertEqual([], compare_mbox(TWO_TEXTS, encoded, {}))
        split = TWO_TEXTS.replace(b"Two texts", b"=?utf-8?Q?=C3?=\r\n =?utf-8?Q?=A6?=")
        self.assertEqual([], compare_mbox(TWO_TEXTS.replace(b"Two texts", "æ".encode()), split, {}))

    def test_rule_address_syntax(self):
        quoted = TWO_TEXTS.replace(b"Anna Example <", b'"Anna Example" <')
        self.assertEqual([], compare_mbox(TWO_TEXTS, quoted, {}))
        self.assertEqual(["mbox.header[from]"],
                         compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"anna@", b"Anna@"), {}))
        group = TWO_TEXTS.replace(b"Bo Example <bo@example.org>", b"Team: bo@example.org, c@example.org;")
        flat = TWO_TEXTS.replace(b"Bo Example <bo@example.org>", b"bo@example.org, c@example.org")
        self.assertEqual(["mbox.header[to]"], compare_mbox(group, flat, {}))

    def test_rule_mime_boundary(self):
        self.assertEqual([], compare_mbox(TWO_TEXTS, mixed(FIRST, SECOND, boundary="z"), {}))

    def test_rule_transfer_encoding(self):
        plain = mixed(FIRST, FILE.replace("base64\n\nAAECAw==", "quoted-printable\n\n=00=01=02=03"))
        self.assertEqual([], compare_mbox(WITH_FILE, plain, {}))

    def test_rule_text_charset(self):
        latin = b"Subject: x\r\nContent-Type: text/plain; charset=iso-8859-1\r\n\r\n\xe6\r\n"
        utf8 = b"Subject: x\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n\xc3\xa6\r\n"
        self.assertEqual([], compare_mbox(latin, utf8, {}))
        self.assertEqual(["mbox.parts[0].content"], compare_mbox(latin, utf8.replace(b"\xa6", b"\xb8"), {}))

    def test_rule_text_line_endings(self):
        self.assertEqual([], compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"\r\n", b"\n"), {}))
        binary = mixed(FIRST, FILE.replace("AAECAw==", base64.b64encode(b"a\r\nb").decode()))
        changed = mixed(FIRST, FILE.replace("AAECAw==", base64.b64encode(b"a\nb").decode()))
        self.assertEqual(["mbox.parts[1].content"], compare_mbox(binary, changed, {}))

    def test_rule_canonical_line_endings(self):
        expected = {"mbox": {"protected": [{"part": "1", "sha256": sha(FIRST.replace("\n", "\r\n").encode())}]}}
        self.assertEqual([], compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"\r\n", b"\n"), expected))

    def test_rule_mbox_final_line_break(self):
        one = b"Subject: x\r\n\r\nText\r\n"
        self.assertEqual([], compare_mbox(one, b"Subject: x\r\n\r\nText", {}))
        self.assertEqual(["mbox.parts[0].content"], compare_mbox(one, b"Subject: x\r\n\r\nText\r\n\r\n\r\n", {}))

    def test_rule_mbox_from_quoting(self):
        data = b"From - x\r\nSubject: a\r\n\r\n>From here\r\n>>From there\r\n>Fromage\r\n\r\n"
        self.assertEqual([b"Subject: a\r\n\r\nFrom here\r\n>From there\r\n>Fromage\r\n"], compare.split_mbox(data))

    def test_rule_implicit_mime_defaults(self):
        bare = b"Subject: x\r\n\r\nText\r\n"
        full = (b"Subject: x\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=us-ascii\r\n"
                b"Content-Transfer-Encoding: 7bit\r\n\r\nText\r\n")
        self.assertEqual([], compare_mbox(bare, full, {}))
        self.assertEqual(["mbox.structure"],
                         compare_mbox(bare, full.replace(b"text/plain", b"text/html"), {}))

    def test_rule_subject_prefix_marker(self):
        self.assertEqual([], compare_pst({"props": {"0x0037": "\x01\x05RE: Hello"}}, {"pst": {"0x0037": "RE: Hello"}}))
        self.assertEqual(["pst.0x0037"],
                         compare_pst({"props": {"0x0037": "\x01\x05RE: Hell"}}, {"pst": {"0x0037": "RE: Hello"}}))

    def test_rule_recipient_name_defaults_to_address(self):
        expected = {"recipients": [{"type": 1, "name": "", "address": "bo@example.org"}]}
        dump = {"recipients": [{"type": 1, "name": "bo@example.org", "address": "bo@example.org"}]}
        self.assertEqual([], compare_pst(dump, expected))
        dump["recipients"][0]["name"] = "Bo"
        self.assertEqual(["pst.recipients"], compare_pst(dump, expected))

    def test_rule_recipient_type_grouping(self):
        def person(kind, who):
            return {"type": kind, "name": who, "address": who + "@example.org"}
        expected = {"recipients": [person(2, "c"), person(1, "a"), person(1, "b")]}
        self.assertEqual([], compare_pst({"recipients": [person(1, "a"), person(1, "b"), person(2, "c")]}, expected))
        self.assertEqual(["pst.recipients"],
                         compare_pst({"recipients": [person(1, "b"), person(1, "a"), person(2, "c")]}, expected))


def note(**changes):
    message = {
        "folder": ["T"], "class": "IPM.Note",
        "props": {"0x0037": "Hello", "0x1000": "Please pay 1,250.00\r\n", "0x0E07": 17},
        "recipients": [{"type": 1, "name": "Bo", "address": "bo@example.org"}],
        "attachments": [{"method": 1, "props": {"0x3707": "a.bin"}, "size": 4, "sha256": sha(b"\0\1\2\3"),
                         "message": None}],
    }
    message = copy.deepcopy(message)
    message["props"].update(changes.pop("props", {}))
    message.update(changes)
    return message


NOTE = {
    "class": "IPM.Note",
    "pst": {"0x0037": "Hello", "0x1082": "absent", "0x0E07": {"mask": 1, "value": 1}},
    "visible": ["Please pay 1,250.00"],
    "recipients": [{"type": 1, "name": "Bo", "address": "bo@example.org"}],
    "attachments": [{"name": "a.bin", "visible": True, "sha256": sha(b"\0\1\2\3")}],
}


def html(text, charset=65001, **binary):
    raw = text.encode("utf-8")
    value = {"size": len(raw), "sha256": sha(raw), "base64": base64.b64encode(raw).decode()}
    value.update(binary)
    return {"0x1013": {k: v for k, v in value.items() if v is not None}, "0x3FDE": charset}


class PstComparison(unittest.TestCase):
    def test_equal(self):
        self.assertEqual([], compare_pst(note(), NOTE))

    def test_missing_message(self):
        self.assertEqual(["pst.message"], compare_pst(None, NOTE))

    def test_wrong_class_value_and_invented_value(self):
        self.assertEqual(["pst.class", "pst.0x0037", "pst.0x1082"],
                         compare_pst(note(**{"class": "IPM.Post"}, props={"0x0037": "Hell", "0x1082": "133"}), NOTE))

    def test_only_the_masked_bits_count(self):
        self.assertEqual([], compare_pst(note(props={"0x0E07": 1}), NOTE))
        self.assertEqual(["pst.0x0E07"], compare_pst(note(props={"0x0E07": 16}), NOTE))
        self.assertEqual(["pst.0x0E07"], compare_pst(note(props={"0x0E07": None}), NOTE))

    def test_visible_text_must_be_present_and_in_order(self):
        expected = dict(NOTE, visible=["pay", "Please"])
        self.assertEqual(["pst.visible[1]"], compare_pst(note(), expected))

    def test_the_html_body_is_what_the_user_sees(self):
        shown = note(props=html("<p>Hello</p>"))
        self.assertEqual(["pst.visible[0]"], compare_pst(shown, NOTE))
        self.assertEqual([], compare_pst(note(props=html("<p>Please <b>pay</b>\r\n 1,250.00</p>")), NOTE))

    def test_hidden_html_is_not_visible(self):
        for markup in ("<!-- Please pay 1,250.00 -->", "<style>Please pay 1,250.00</style>",
                       "<title>Please pay 1,250.00</title>"):
            self.assertEqual(["pst.visible[0]"], compare_pst(note(props=html(markup)), NOTE))

    def test_html_without_bytes_in_the_dump_is_unverified(self):
        self.assertEqual(["unverified:pst.visible[0]"], compare_pst(note(props=html("x", base64=None)), NOTE))

    def test_unreadable_value_is_unverified(self):
        self.assertEqual(["unverified:pst.0x0037"], compare_pst(note(props={"0x0037": {"error": "bad"}}), NOTE))
        self.assertEqual(["unverified:pst.0x1082"], compare_pst(note(props={"0x1082": {"error": "bad"}}), NOTE))
        self.assertEqual(["unverified:pst.attachments[0].content"], compare_pst(note(attachments=[
            {"method": 1, "props": {"0x3707": "a.bin"}, "error": "bad"}]), NOTE))

    def test_unreadable_lists_are_unverified(self):
        self.assertEqual(["unverified:pst.recipients"], compare_pst(note(recipients={"error": "bad"}), NOTE))
        self.assertEqual(["unverified:pst.attachments"], compare_pst(note(attachments={"error": "bad"}), NOTE))

    def test_attachment_differences(self):
        def with_attachment(**changes):
            message = note()
            message["attachments"][0].update(changes)
            return message
        self.assertEqual(["pst.attachments[1]"], compare_pst(
            note(attachments=note()["attachments"] * 2), NOTE))
        self.assertEqual(["pst.attachments[0]"], compare_pst(note(attachments=[]), NOTE))
        self.assertEqual(["pst.attachments[0].content"], compare_pst(with_attachment(sha256=sha(b"")), NOTE))
        self.assertEqual(["pst.attachments[0].name"], compare_pst(with_attachment(props={"0x3707": "b"}), NOTE))
        self.assertEqual(["pst.attachments[0].visible"],
                         compare_pst(with_attachment(props={"0x3707": "a.bin", "0x7FFE": True}), NOTE))

    def test_attached_mail_must_stay_a_message(self):
        expected = dict(NOTE, attachments=[{"visible": True, "message": {"pst": {"0x0037": "Inner"}}}])
        inner = {"method": 5, "props": {}, "message": note(props={"0x0037": "Inner"})}
        self.assertEqual([], compare_pst(note(attachments=[inner]), expected))
        inner["message"]["props"]["0x0037"] = "Other"
        self.assertEqual(["pst.attachments[0].message.0x0037"], compare_pst(note(attachments=[inner]), expected))
        self.assertEqual(["pst.attachments[0].message"], compare_pst(note(), expected))
        inner["message"] = {"error": "bad"}
        self.assertEqual(["unverified:pst.attachments[0].message"], compare_pst(note(attachments=[inner]), expected))

    def test_recoverable_text_may_be_anywhere_in_the_message(self):
        expected = {"recoverable": ["Long subject in full", "second@example.org"]}
        headers = "Subject: =?utf-8?Q?Long_subject?=\r\n =?utf-8?Q?_in_full?=\r\nFrom: a@example.org,\r\n second@example.org\r\n"
        self.assertEqual([], compare_pst(note(props={"0x007D": headers}), expected))
        self.assertEqual(["pst.recoverable[0]", "pst.recoverable[1]"], compare_pst(note(), expected))

    def test_recoverable_text_may_be_inside_a_stored_file(self):
        # The dump has only hashes of files, so the expectation names the file that holds the text.
        expected = {"recoverable": [{"text": "Room 7", "orFile": sha(b"\0\1\2\3")}]}
        self.assertEqual([], compare_pst(note(), expected))
        self.assertEqual(["pst.recoverable[0]"], compare_pst(note(attachments=[]), expected))
        self.assertEqual([], compare_pst(note(attachments=[], props={"0x1000": "In Room 7"}), expected))

    def test_pending_native_check_is_listed_and_fails_only_in_release(self):
        expected = {"pst": {"0x0037": {"value": "Hello there", "pendingNative": True}}}
        self.assertEqual([], compare_pst(note(), expected))
        self.assertEqual(["pending-native:pst.0x0037"], compare_pst(note(), expected, "release"))
        checks = compare.check_pst(note(), expected)
        self.assertEqual(["pst.0x0037"], compare.judge(checks, [], "development").pending)

    def test_pending_native_is_not_a_pass_even_when_the_value_matches(self):
        expected = {"pst": {"0x0037": {"value": "Hello", "pendingNative": True}}}
        self.assertEqual(["pending-native:pst.0x0037"], compare_pst(note(), expected, "release"))

    def test_pending_attachments_whole_or_in_part(self):
        listed = [{"name": "b.bin", "visible": True, "sha256": sha(b"")}]
        expected = {"attachments": {"value": listed, "pendingNative": True}}
        self.assertEqual([], compare_pst(note(), expected))
        self.assertEqual([], compare_pst(note(attachments=[]), expected))
        self.assertEqual(["pending-native:pst.attachments[0]"], compare_pst(note(attachments=[]), expected, "release"))
        listed[0]["name"] = {"value": "b.bin", "pendingNative": True}
        self.assertEqual(["pst.attachments[0].content"], compare_pst(note(), {"attachments": listed}))

    def test_known_failure_with_the_time_of_the_run(self):
        window = (compare.filetime(1_700_000_000), compare.filetime(1_700_000_010))
        inside, outside = str(compare.filetime(1_700_000_005)), str(compare.filetime(1_700_000_011))
        entry = known("pst.0x0039", "absent", {"runTime": True})
        for value, verdict in ((inside, []), (outside, ["changed:pst.0x0039"]), ("nonsense", ["changed:pst.0x0039"])):
            checks = compare.check_pst(note(props={"0x0039": value}), {"pst": {"0x0039": "absent"}})
            self.assertEqual(verdict, compare.judge(checks, [entry], "development", window).errors)
        self.assertEqual(["changed:pst.0x0039"], compare.judge(checks, [entry]).errors)
        header = dict(entry, check="mbox.header[date]")
        for text, verdict in (("Tue, 14 Nov 2023 22:13:25 +0000", []),
                              ("Tue, 14 Nov 2023 22:14:25 +0000", ["changed:mbox.header[date]"])):
            check = compare.Check("mbox.header[date]", "fail", "absent", [text])
            self.assertEqual(verdict, compare.judge([check], [header], "development", window).errors)

    def test_the_time_of_the_run_is_never_an_expectation(self):
        for bad in ({"pst": {"0x0039": {"runTime": True}}},
                    {"knownFailures": [known("pst.0x0039", {"runTime": True}, "1")]}):
            with self.assertRaises(ValueError):
                compare_pst(note(), bad)

    def test_value_stored_without_data_is_neither_absent_nor_a_match(self):
        empty = note(props={"0x1013": None, "0x0037": None})
        self.assertEqual(["pst.0x0037", "pst.0x1013"],
                         compare_pst(empty, {"pst": {"0x0037": "Hello", "0x1013": "absent"}}))
        self.assertEqual([], compare_pst(empty, {"pst": {"0x0037": "", "0x1013": {"size": 0, "sha256": sha(b"")}}}))

    def test_a_message_error_is_unverified_and_a_notice_is_not(self):
        self.assertEqual(["unverified:pst.readable"], compare_pst(note(error="bad"), NOTE))
        self.assertEqual([], compare_pst(note(notices=["Missing Sub-Node Tree on message"]), NOTE))

    def test_a_report_shows_its_report_text(self):
        report = note(**{"class": "REPORT.IPM.Note.NDR"}, props={"0x1000": "other", "0x1001": "Not delivered"})
        self.assertEqual([], compare_pst(report, {"visible": ["Not delivered"]}))

    def test_attachment_type(self):
        listed = [{"visible": True, "mimeType": "multipart/signed"}]
        message = note()
        message["attachments"][0]["props"]["0x370E"] = "text/plain"
        self.assertEqual(["pst.attachments[0].type"], compare_pst(message, {"attachments": listed}))
        message["attachments"][0]["props"]["0x370E"] = "multipart/signed"
        self.assertEqual([], compare_pst(message, {"attachments": listed}))

    def test_what_only_a_client_can_show_is_pending(self):
        self.assertEqual(["pending-native:pst.native[0]"],
                         compare_pst(note(), {"native": ["The signature is valid"]}, "release"))

    def test_named_property_guid_case_and_braces(self):
        key = "{00020329-0000-0000-C000-000000000046}:Keywords"
        dump = note(props={"00020329-0000-0000-c000-000000000046:Keywords": ["Work"]})
        self.assertEqual([], compare_pst(dump, {"pst": {key: ["Work"]}}))
        self.assertEqual(["pst." + key], compare_pst(dump, {"pst": {key: ["Home"]}}))

    def test_unknown_expectation_is_refused(self):
        for bad in ({"visibel": []}, {"mbox": {"heeders": {}}}, {"attachments": [{"nmae": "x"}]},
                    {"knownFailures": [{"check": "x"}]}):
            with self.assertRaises(ValueError):
                compare_pst(note(), bad)


class Splitting(unittest.TestCase):
    def test_messages_and_separator_line(self):
        data = b"From - a\r\nSubject: 1\r\n\r\nx\r\n\r\nFrom - b\r\nSubject: 2\r\n\r\ny\r\n\r\n"
        self.assertEqual([b"Subject: 1\r\n\r\nx\r\n", b"Subject: 2\r\n\r\ny\r\n"], compare.split_mbox(data))

    def test_joining_and_splitting_returns_the_same_bytes(self):
        messages = [b"Subject: 1\r\n\r\nFrom me\r\n>From you\r\n", b"Subject: 2\n\ny\n", b"\r\n"]
        self.assertEqual(messages, compare.split_mbox(compare.join_mbox(messages)))

    def test_text_before_the_first_separator_is_refused(self):
        with self.assertRaises(ValueError):
            compare.split_mbox(b"lost text\r\nFrom - a\r\n\r\n")


if __name__ == "__main__":
    unittest.main()
