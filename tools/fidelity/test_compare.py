# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests for the comparison itself: every kind of loss is seen, every ignored difference has a rule."""

import base64
import copy
import hashlib
import os
import sys
import time
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import compare
from compare import compare_mbox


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

    def test_encoded_tag_names_are_read(self):
        def found(key):
            return compare_mbox(TWO_TEXTS, b"X-Mozilla-Keys: " + key + b"\r\n" + TWO_TEXTS, {"mbox": {"state": {"keywords": ["Bl\u00e5 1"]}}})
        self.assertNotIn("mbox.state.keywords", found(b"cmtag_42l_c3_a5_201"))
        for key in (b"cmtag_42l_c3_a5", b"cmtag_42l_c3_201", b"cmtag42l", b"Bl 1"):
            self.assertIn("mbox.state.keywords", found(key))

    def test_a_standard_tag_equals_a_tag_with_its_name_only(self):
        def found(key):
            return compare_mbox(b"X-Mozilla-Keys: $label1\r\n" + TWO_TEXTS, b"X-Mozilla-Keys: " + key + b"\r\n" + TWO_TEXTS, {"mbox": {"state": {"keywords": ["Important"]}}})
        self.assertNotIn("mbox.state.keywords", found(b"cmtag_49mportant"))
        for key in (b"$label2", b"cmtag_57ork", b"important"):
            self.assertIn("mbox.state.keywords", found(key))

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
        expected = {"mbox": {"headers": {"Subject": ["Two texts"], "Date": "absent", "MIME-Version": ["1.0"],
                                         "From": ["Anna Example <anna@example.com>"],
                                         "To": ["Bo Example <bo@example.org>"], "Message-ID": ["<two@example.com>"]},
                             "parts": [{"type": "text/plain", "sha256": sha(b"Please pay 1,250.00")},
                                       {"type": "text/plain", "sha256": sha(b"Second text")}]}}
        self.assertEqual([], compare_mbox(None, TWO_TEXTS, expected))
        self.assertEqual(["mbox.parts[1].content"],
                         compare_mbox(None, TWO_TEXTS.replace(b"Second", b"2nd"), expected))
        self.assertEqual(["mbox.header[x-added]"], compare_mbox(None, b"X-Added: 1\r\n" + TWO_TEXTS, expected))

    def test_damaged_part_is_judged_by_what_is_recoverable(self):
        original = WITH_FILE.replace(b"AAECAw==", b"AA*ECAw==")
        parts = [{"type": "text/plain", "sha256": sha(b"Please pay 1,250.00")},
                 {"type": "application/octet-stream", "sha256": sha(b"\0\1\2\3"), "damaged": True}]
        expected = {"mbox": {"parts": parts}}
        self.assertEqual([], compare_mbox(original, original, expected))
        self.assertEqual([], compare_mbox(original, WITH_FILE, expected))
        self.assertEqual(["mbox.parts[1].content"],
                         compare_mbox(original, WITH_FILE.replace(b"AAECAw==", b"AAEC"), expected))

    def test_missing_closing_boundary_is_reported(self):
        self.assertEqual(["mbox.open-multiparts"], compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"--b1--\r\n", b""), {}))

    def test_text_file_is_compared_byte_for_byte(self):
        def with_file(data, kind="text/csv", head="", **names):
            disposition = names.get("disposition", "attachment; filename=a")
            return mixed(FIRST, f"Content-Type: {kind}{head}\nContent-Disposition: {disposition}\n"
                                f"Content-Transfer-Encoding: base64\n\n{base64.b64encode(data).decode()}")
        latin = "bl\u00e5b\u00e6r\n".encode("latin-1")
        for kind in ("text/csv", "text/plain", "text/html"):
            original = with_file(latin, kind, "; charset=iso-8859-1")
            self.assertEqual([], compare_mbox(original, original, {}))
            for changed in (latin.replace(b"\n", b"\r\n"), latin.decode("latin-1").encode("utf-8")):
                self.assertEqual(["mbox.parts[1].content"],
                                 compare_mbox(original, with_file(changed, kind, "; charset=iso-8859-1"), {}))
            self.assertEqual(["mbox.parts[1].parameters"], compare_mbox(original, with_file(latin, kind), {}))
        # A name alone, or the disposition alone, is enough. The result cannot decide that it is text.
        named = with_file(b"a\n", disposition="inline; filename=a")
        self.assertEqual(["mbox.parts[1].content"],
                         compare_mbox(named, with_file(b"a\r\n", disposition="inline; filename=a"), {}))
        nameless = with_file(b"a\n", disposition="attachment")
        self.assertEqual(["mbox.parts[1].content", "mbox.parts[1].disposition"],
                         compare_mbox(nameless, with_file(b"a\r\n", disposition="inline"), {}))

    def test_changed_mime_version_is_reported(self):
        self.assertEqual(["mbox.header[mime-version]"],
                         compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"MIME-Version: 1.0\r\n", b""), {}))
        self.assertEqual(["mbox.header[mime-version]"],
                         compare_mbox(TWO_TEXTS, TWO_TEXTS.replace(b"Version: 1.0", b"Version: 2.0"), {}))

    def test_other_headers_of_a_part_are_compared(self):
        original = WITH_FILE.replace(b"Content-Disposition", b"X-Attachment-Id: 7\r\nContent-Disposition")
        self.assertEqual(["mbox.parts[1].header[x-attachment-id]"], compare_mbox(original, WITH_FILE, {}))
        self.assertEqual(["mbox.parts[1].header[x-attachment-id]"], compare_mbox(WITH_FILE, original, {}))

    def test_disposition_encoding_and_headers_of_a_container_are_compared(self):
        inner = ('Content-Type: multipart/mixed; boundary="b2"{}\n\n--b2\nContent-Type: text/plain\n\nDeep\n--b2--')
        original = mixed(FIRST, inner.format(""))
        for extra in ("\nContent-Disposition: attachment; filename=x", "\nContent-Transfer-Encoding: base64",
                      "\nX-Note: 1", "; charset=utf-8"):
            self.assertEqual(["mbox.containers"], compare_mbox(original, mixed(FIRST, inner.format(extra)), {}), extra)

    def test_every_status_bit_is_compared(self):
        original = b"X-Mozilla-Status: 0011\r\nX-Mozilla-Status2: 10000000\r\n" + TWO_TEXTS
        self.assertEqual(["mbox.state.otherBits"], compare_mbox(original, original.replace(b"0011", b"0001"), {}))
        self.assertEqual(["mbox.state.status2"], compare_mbox(original, original.replace(b"10000000", b"00000000"), {}))

    def test_charset_of_a_file_that_is_not_text_is_compared(self):
        original = WITH_FILE.replace(b"octet-stream;", b"octet-stream; charset=x;")
        self.assertEqual(["mbox.parts[1].parameters"], compare_mbox(original, WITH_FILE, {}))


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

    def test_a_comment_beside_an_address_counts(self):
        noted = TWO_TEXTS.replace(b"<bo@example.org>", b"<bo@example.org> (on leave)")
        moved = TWO_TEXTS.replace(b"Bo Example <bo@example.org>", b"Bo Example (on leave) <bo@example.org>")
        self.assertEqual([], compare_mbox(noted, noted, {}))
        self.assertEqual([], compare_mbox(noted, moved, {}))
        for before, after in ((noted, TWO_TEXTS), (TWO_TEXTS, noted), (noted, noted.replace(b"on leave", b"away"))):
            self.assertEqual(["mbox.header[to]"], compare_mbox(before, after, {}))
        old = TWO_TEXTS.replace(b"Bo Example <bo@example.org>", b"bo@example.org (Bo Example)")
        self.assertEqual([], compare_mbox(TWO_TEXTS, old, {}), "the old way to write a display name")
        lone = TWO_TEXTS.replace(b"<bo@example.org>", b"<bo@example.org>, (all)")
        self.assertEqual(["mbox.header[to]"], compare_mbox(lone, TWO_TEXTS, {}))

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

    def test_rule_added_location(self):
        def mail(link="cid:x%40y", number="x@y", **fields):
            lines = "".join(f"{name.replace('_', '-')}: {value}\n" for name, value in fields.items())
            return mixed(f'Content-Type: text/html; charset=utf-8\n\n<img src="{link}">',
                         f"Content-Type: image/png\nContent-ID: <{number}>\n{lines}Content-Transfer-Encoding: base64\n\nAAECAw==")

        def proof(place="cid:x%40y", number="x@y", data=b"\0\1\2\3"):
            return "content-location; sha256=" + sha(f"{number}\n{place}\n".encode() + data)
        location, mark = "mbox.parts[1].header[content-location]", "mbox.parts[1].header[x-continumail-added]"
        self.assertEqual([], compare_mbox(mail(), mail(X_ContinuMail_Added=proof(), Content_Location="cid:x%40y"), {}))
        for place, stated in (("cid:x%40y", proof(data=b"")), ("cid:x%40y", proof(number="z@y")),
                              ("cid:%78@y", proof("cid:%78@y"))):  # the last one is not in the text
            self.assertEqual({location, mark}, set(compare_mbox(
                mail(), mail(X_ContinuMail_Added=stated, Content_Location=place), {})))
        self.assertEqual([location], compare_mbox(mail(), mail(Content_Location="cid:x%40y"), {}))
        self.assertEqual({location, mark}, set(compare_mbox(mail("cid:x@y"), mail(
            "cid:x@y", X_ContinuMail_Added=proof("cid:x@y"), Content_Location="cid:x@y"), {})), "it was not needed")
        self.assertEqual([location], compare_mbox(mail(Content_Location="cid:x%40y"), mail(
            X_ContinuMail_Added=proof(), Content_Location="cid:x%40y"), {}), "a genuine one may not be claimed")

    def test_rule_added_copy(self):
        def picture(data, number="x@y", *lines):
            fields = "".join(line + "\n" for line in ([f"Content-ID: <{number}>"] if number else []) + list(lines))
            return f"Content-Type: image/png\n{fields}Content-Transfer-Encoding: base64\n\n{data}"

        def mail(*parts, link="cid:x@y"):
            return mixed(f'Content-Type: text/html; charset=utf-8\n\n<img src="{link}">', *parts).replace(b"multipart/mixed", b"multipart/related")

        def copy(data="AAEC", proof=b"\0\1\2", place="cid:x@y", number=None, disposition="inline"):
            return picture(data, number, f"Content-Disposition: {disposition}", f"Content-Location: {place}",
                           "X-ContinuMail-Added: copy; sha256=" + sha(f"\n{place}\n".encode() + proof))
        first, second = picture("AAEC"), picture("AwQF")
        plain = mail(first, second)
        self.assertEqual([], compare_mbox(plain, mail(first, second, copy()), {}))
        for name, result in {
                "wrong proof": mail(first, second, copy(proof=b"")),
                "the picture that is shown already": mail(first, second, copy("AwQF", b"\3\4\5")),
                "a picture that is not in the mail": mail(first, second, copy("BgcI", b"\6\7\x08")),
                "a link that is not in the text": mail(first, second, copy(place="cid:z@y")),
                "with an ID": mail(first, second, copy(number="x@y")),
                "listed as a file": mail(first, second, copy(disposition="attachment")),
                "not the last one": mail(first, copy(), second),
                "twice": mail(first, second, copy(), copy())}.items():
            with self.subTest(name):
                self.assertNotEqual([], compare_mbox(plain, result, {}))
        self.assertNotEqual([], compare_mbox(plain, mail(second, copy()), {}), "the picture itself is gone")
        self.assertNotEqual([], compare_mbox(mail(first), mail(first, copy()), {}), "it was not needed")
        self.assertNotEqual([], compare_mbox(mail(first, second, copy()), plain, {}), "one of the source may not go")

    def test_rule_implicit_mime_defaults(self):
        bare = b"Subject: x\r\n\r\nText\r\n"
        full = (b"Subject: x\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=us-ascii\r\n"
                b"Content-Transfer-Encoding: 7bit\r\n\r\nText\r\n")
        self.assertEqual([], compare_mbox(bare, full, {}))
        self.assertEqual(["mbox.structure"],
                         compare_mbox(bare, full.replace(b"text/plain", b"text/html"), {}))

    def test_rule_boundary_repair(self):
        still_open = TWO_TEXTS.replace(b"--b1--\r\n", b"")
        self.assertEqual([], compare_mbox(still_open, TWO_TEXTS, {}))
        self.assertEqual([], compare_mbox(still_open, still_open, {}))
        self.assertEqual(["mbox.open-multiparts"], compare_mbox(TWO_TEXTS, still_open, {}))

    def test_rule_container_transfer_encoding(self):
        eight = TWO_TEXTS.replace(b"MIME-Version: 1.0", b"MIME-Version: 1.0\r\nContent-Transfer-Encoding: 8bit")
        self.assertEqual([], compare_mbox(eight, TWO_TEXTS, {}))
        self.assertEqual(["mbox.containers"], compare_mbox(eight.replace(b"8bit", b"x-packed"), TWO_TEXTS, {}))

    def test_rule_related_type(self):
        inner = ('Content-Type: multipart/related; boundary="r"{}\n\n--r\nContent-Type: text/html\n\n<p>Hi</p>\n--r\n'
                 'Content-Type: image/png\nContent-Transfer-Encoding: base64\n\nAAEC\n--r--')
        without, stated = mixed(FIRST, inner.format("")), mixed(FIRST, inner.format('; type="text/html"'))
        self.assertEqual([], compare_mbox(without, stated, {}))
        for more in ('; type="text/plain"', '; type="image/png"', '; type="text/html"; start="<a@example.com>"'):
            self.assertEqual(["mbox.containers"], compare_mbox(without, mixed(FIRST, inner.format(more)), {}), more)
        self.assertEqual(["mbox.containers"], compare_mbox(stated, without, {}), "one that the mail had may not go")
        other = inner.replace("multipart/related", "multipart/alternative")
        self.assertEqual(["mbox.containers"], compare_mbox(mixed(FIRST, other.format("")), mixed(FIRST, other.format('; type="text/html"')), {}))

    def test_the_last_line_break_that_outlook_dropped(self):
        """Rule: mbox-final-line-break. Mbox writes it again, so the text of the original is right as well."""
        def failed(found, original="Text\n", stored="Text", check="pst.0x1000"):
            checks = [compare.Check(check, "pass" if found == original else "fail", original, found)]
            return [c.id for c in compare.apply_changes(checks, [{"check": check, "value": stored, "reason": "Outlook drops it."}])[0] if c.status != "pass"]
        self.assertEqual([], failed("Text"))
        self.assertEqual([], failed("Text\n"))
        for wrong in ("Text\n\n", "Tex\n", "text\n", "", "\nText"):
            self.assertEqual(["pst.0x1000"], failed(wrong), repr(wrong))
        self.assertEqual(["pst.0x1000"], failed("Text\n", original="Text\n\n"), "only one line break")
        self.assertEqual(["pst.0x1000"], failed("Other\n", original="Other\n"), "Outlook changed more than that")
        self.assertEqual(["pst.0x0037"], failed("Text\n", check="pst.0x0037"), "only the text of the mail itself")

    def test_rule_blank_lines_outside_parts(self):
        blank = TWO_TEXTS.replace(b"\r\n\r\n--b1", b"\r\n\r\n\r\n\r\n--b1", 1)
        self.assertEqual([], compare_mbox(TWO_TEXTS, blank, {}))
        for text in (b"Read this", b" "):
            self.assertEqual(["mbox.outside-parts"], compare_mbox(
                TWO_TEXTS.replace(b"\r\n\r\n--b1", b"\r\n\r\n" + text + b"\r\n--b1", 1), TWO_TEXTS, {}))

    def test_rule_repeated_file_name(self):
        once = WITH_FILE.replace(b"octet-stream; name=a.bin", b"octet-stream")
        self.assertEqual([], compare_mbox(WITH_FILE, once, {}))
        other = WITH_FILE.replace(b"; name=a.bin", b"; name=b.bin")
        self.assertEqual(["mbox.parts[1].parameters"], compare_mbox(other, once, {}))

    def test_rule_subject_prefix_marker(self):
        def subject(raw):
            return compare_pst({"props": {"0x0037": raw}}, {"pst": {"0x0037": "RE: Hello"}})
        self.assertEqual([], subject("\x01\x05RE: Hello"))
        self.assertEqual(["pst.0x0037"], subject("\x01\x05RE: Hell"))
        self.assertEqual(["pst.0x0037.prefix"], subject("\x01\x01RE: Hello"))
        self.assertEqual(["pst.0x0037.prefix"], subject("RE: Hello"))
        for plain in ("Read: Hello", "1: Hello", "Hello"):
            for raw in ("\x01\x01" + plain, plain):
                self.assertEqual([], compare_pst({"props": {"0x0037": raw}}, {"pst": {"0x0037": plain}}))
            self.assertEqual(["pst.0x0037.prefix"],
                             compare_pst({"props": {"0x0037": "\x01\x05" + plain}}, {"pst": {"0x0037": plain}}))

    def test_rule_empty_text_property(self):
        for props in ({}, {"0x1000": None}, {"0x1000": ""}):
            self.assertEqual([], compare_pst({"props": props}, {"pst": {"0x1000": ""}}))
        self.assertEqual(["pst.0x1000"], compare_pst({"props": {"0x1000": " "}}, {"pst": {"0x1000": ""}}))
        self.assertEqual(["pst.0x1000"], compare_pst({"props": {}}, {"pst": {"0x1000": "x"}}))

    def test_rule_class_case(self):
        self.assertEqual([], compare_pst({"class": "Report.IPM.Note.IPNRN"}, {"class": "REPORT.IPM.Note.IPNRN"}))
        self.assertEqual(["pst.class"], compare_pst({"class": "IPM.Note"}, {"class": "REPORT.IPM.Note.IPNRN"}))

    def test_rule_report_class(self):
        details = {"method": 1, "props": {"0x3707": "details.txt"}, "sha256": sha(b"d"), "message": None}
        expected = {"class": "REPORT.IPM.Note.NDR", "pst": {"0x1000": "Lost"}, "visible": ["Lost"],
                    "recoverable": [{"text": "5.1.1", "orFile": sha(b"d")}],
                    "attachments": [{"name": "details.txt", "sha256": sha(b"d"), "inReport": True}]}
        plain = {"class": "IPM.Note", "props": {"0x1000": "Lost"}, "attachments": [details]}
        self.assertEqual([], compare_pst(plain, expected))
        self.assertEqual(["pst.attachments[0]", "pst.recoverable[0]"],
                         compare_pst(dict(plain, attachments=[]), expected))
        report = {"class": "REPORT.IPM.Note.NDR", "props": {"0x1001": "Lost"}, "attachments": []}
        self.assertEqual(["pst.recoverable[0]"], compare_pst(report, expected))
        self.assertEqual(["pst.0x1000", "pst.visible", "pst.recoverable[0]"],
                         compare_pst(dict(report, props={"0x1001": "Lo"}), expected))
        self.assertEqual([], compare_pst(plain, dict(expected, **{"class": "REPORT.IPM.Note.Delayed.DR"})))
        self.assertIn("pst.class", compare_pst(plain, dict(expected, **{"class": "REPORT.IPM.Note.Delayed"})))  # no class of Outlook
        for other in ("IPM.Garbage", "REPORT.IPM.Note.Delayed.DR"):
            self.assertIn("pst.class", compare_pst(dict(plain, **{"class": other}), expected))
        with self.assertRaises(ValueError):
            compare_pst(plain, dict(expected, recoverable=[]))

    def test_rule_short_file_name(self):
        def stored(name, short):
            message = complete(note(attachments=[{"method": 1, "props": {"0x3707": name, "0x3704": short}, "size": 4,
                                         "sha256": sha(b"\0\1\2\3"), "message": None}]))
            return compare.compare_pst(message, expect(attachments=[{**NOTE["attachments"][0], "name": name}]))
        for name, short in (("a.bin", "a.bin"), ("encrypted.asc", "encrypte.asc"), ("page.html", "page.htm"),
                            ("Untitled attachment 4.pdf", "Untitled.pdf"), ("long name.html", "long name.html")):
            self.assertEqual([], stored(name, short))
        for name, short in (("a.bin", "evil.exe"), ("encrypted.asc", "encrypte.exe"), ("a.bin", None)):
            self.assertEqual(["pst.attachments[0].0x3704"], stored(name, short))

    def test_rule_attached_mail_name(self):
        inner = {"method": 5, "props": {"0x3001": "Offer.eml (377 bytes)", "0x3705": 5}, "message": {"props": {}}}
        expected = {"attachments": [{"name": "Offer.eml", "message": {}}]}
        self.assertEqual([], compare_pst({"attachments": [inner]}, expected))
        inner["props"]["0x3001"] = "Offer (377 bytes)"
        self.assertEqual(["pst.attachments[0].name"], compare_pst({"attachments": [inner]}, expected))

    def test_rule_html_whitespace(self):
        def shown(markup, *texts):
            props = html(markup)
            return compare_pst({"props": props}, {"pst": {"0x1013": markup}, "visible": list(texts)})
        self.assertEqual([], shown("<p>Pay\r\n \t <b>now</b> </p>  <p>or later</p>", "Pay now\nor later"))
        self.assertEqual(["pst.visible"], shown("<p>Pay now or later</p>", "Pay now\nor later"))
        self.assertEqual(["pst.visible"], shown("<p>Paynow</p>", "Pay now"))
        self.assertEqual([], shown("<p>Pay&nbsp; now<br><br>x</p>", "Pay\u00a0 now\n\nx"))
        self.assertEqual(["pst.visible"], shown("<p>Pay&nbsp;now</p>", "Pay now"))
        self.assertEqual([], shown("<pre>a  b\nc</pre>", "a  b\nc"))
        self.assertEqual(["pst.visible"], shown("<pre>a b\nc</pre>", "a  b\nc"))

    def test_rule_shown_text_parts(self):
        def shown(text):
            return compare_pst({"props": {"0x1000": text}}, {"pst": {"0x1000": text}, "visible": ["One", "Two"]})
        for text in ("One\r\nTwo", "One\r\n\r\nTwo\r\n"):
            self.assertEqual([], shown(text))
        for text in ("One Two", "OneTwo", "One\nand\nTwo", "One\nTwo\nThree", "Zero\nOne\nTwo", "Two\nOne", "One"):
            self.assertEqual(["pst.visible"], shown(text), text)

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


def complete(message, expected=None):
    """Adds what every stored message has besides the facts a test is about. LostProperties tests those."""
    def add(props, values):
        for key, value in values.items():
            if value != "absent":
                props.setdefault(key, value)
    expected = expected or NOTE
    props = message.setdefault("props", {})
    add(props, {key: value for key, value in compare._derived(message.get("class", "absent"), {}, expected).items()
                if key not in compare.MAY_BE_ABSENT["message"] and value != ""})
    for person in message["recipients"] if isinstance(message.get("recipients"), list) else []:
        name, address = person["name"], person["address"]
        if isinstance(name, str):
            entry = {"sha256": sha(compare.one_off_entry(name, address, 0x8001)), "size": 1}
            add(person.setdefault("props", {}), {"0x0C15": person["type"], "0x0FFF": entry, "0x3001": name,
                                                 "0x3002": "SMTP", "0x3003": address})
    inner = [entry.get("message") for entry in compare._pending(expected.get("attachments", []))[0]]
    for i, item in enumerate(message["attachments"] if isinstance(message.get("attachments"), list) else []):
        name = item.setdefault("props", {}).get("0x3707")
        add(item["props"], {"0x3705": 5 if i < len(inner) and inner[i] else 1})
        if isinstance(name, str) and item.get("method") != 5:
            add(item["props"], {"0x3001": name, "0x3703": os.path.splitext(name)[1] or "absent", "0x3704": name})
        if isinstance(item.get("message"), dict) and "error" not in item["message"] and i < len(inner) and inner[i]:
            complete(item["message"], inner[i])
    return message


def compare_pst(message, expected, mode="development"):
    """For tests about other facts than the ones that follow from them."""
    if message is not None:
        message = complete(copy.deepcopy(message), expected)
        page = message["props"].get("0x3FDE", "absent")
        expected = {**expected, "pst": {"0x3FDE": page, **expected.get("pst", {})}}
    return compare.compare_pst(message, expected, mode)


NOTE = {
    "class": "IPM.Note",
    "pst": {"0x0037": "Hello", "0x1000": "Please pay 1,250.00\r\n", "0x1082": "absent",
            "0x0E07": {"mask": 1, "value": 1}},
    "visible": ["Please pay 1,250.00"],
    "recipients": [{"type": 1, "name": "Bo", "address": "bo@example.org"}],
    "attachments": [{"name": "a.bin", "hidden": "absent", "sha256": sha(b"\0\1\2\3")}],
}


def expect(**changes):
    """NOTE with other facts. A fact set to None is not stated."""
    expected = {**NOTE, **changes, "pst": {**NOTE["pst"], **changes.get("pst", {})}}
    return {key: value for key, value in expected.items() if value is not None}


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

    def test_the_whole_shown_body_is_compared(self):
        for text in ("Please pay 1,250.00 now", "Now please pay 1,250.00", "Please pay", "Please pay 1,250.00\nLater"):
            message = note(props={"0x1000": text})
            self.assertEqual(["pst.visible"], compare_pst(message, expect(pst={"0x1000": text})), text)

    def test_several_text_parts_are_all_in_the_plain_body(self):
        expected = expect(pst={"0x1000": {"texts": ["Please pay", "1,250.00"]}}, visible=["Please pay", "1,250.00"])
        self.assertEqual([], compare_pst(note(props={"0x1000": "Please pay\r\n\r\n1,250.00\r\n"}), expected))
        for text in ("Please pay\r\n", "1,250.00\r\nPlease pay", "Please pay\r\n1,250.00\r\nmore", "Please pay 1,250.00"):
            self.assertEqual(["pst.0x1000", "pst.visible"], compare_pst(note(props={"0x1000": text}), expected), text)

    def test_a_binary_property_may_hold_the_text(self):
        """The UID of a meeting is inside 0x0003, which the dump shows as a hash."""
        key, value = "{6ed8da90-450b-101b-98da-00aa003f1305}:0x0003", {"sha256": sha(b"uid"), "size": 3}
        expected = expect(recoverable=[{"text": "uid", "orProperty": {key: value}}])
        self.assertNotIn("pst.recoverable[0]", compare_pst(note(props={key: value}), expected))
        self.assertIn("pst.recoverable[0]", compare_pst(note(props={key: {"sha256": sha(b"x"), "size": 1}}), expected))

    def test_a_star_may_be_a_flag_instead_of_text(self):
        expected = expect(recoverable=[{"text": "Star", "orProperty": {"0x1090": 2}}],
                          pst={"0x1090": {"value": 2, "pendingNative": True}})
        for value, failed in ((2, []), (1, ["pst.recoverable[0]"])):
            checks = compare.check_pst(complete(note(props={"0x1090": value})), expected)
            self.assertEqual(failed, [c.id for c in checks if c.status == "fail"])

    def test_the_html_body_is_what_the_user_sees(self):
        def shown(markup):
            return compare_pst(note(props=html(markup)), expect(pst={"0x1013": markup}))
        self.assertEqual(["pst.visible"], shown("<p>Hello</p>"))
        self.assertEqual([], shown("<p>Please <b>pay</b>\r\n 1,250.00</p>"))
        for markup in ("<!-- Please pay 1,250.00 -->", "<style>Please pay 1,250.00</style>",
                       "<title>Please pay 1,250.00</title>"):
            self.assertEqual(["pst.visible"], shown(markup), markup)

    def test_the_html_itself_is_compared(self):
        changed = compare_pst(note(props=html("<p><i>Please</i> pay 1,250.00</p>")),
                              expect(pst={"0x1013": "<p><b>Please</b> pay 1,250.00</p>"}))
        self.assertEqual(["pst.0x1013"], changed)

    def test_html_without_bytes_in_the_dump_is_unverified(self):
        self.assertEqual(["unverified:pst.0x1013", "unverified:pst.visible"],
                         compare_pst(note(props=html("x", base64=None)), expect(pst={"0x1013": "x"})))

    def test_a_property_that_nobody_stated_fails(self):
        for key, value in (("0x0017", 2), ("0x0036", 2), ("0x1090", 2), ("0x0C1A", "Eve"), ("0x0C1F", "eve@example.com"),
                           ("0x0042", "Eve"), ("0x0065", "eve@example.com"), ("0x1081", 102), ("0x1234", None),
                           ("{00020329-0000-0000-C000-000000000046}:Keywords", ["Work"])):
            self.assertEqual(["pst." + key], compare_pst(note(props={key: value}), NOTE))
        for key in compare.UNCHECKED_PROPERTIES["message"]:
            self.assertEqual([], compare_pst(note(props={key: 1}), NOTE), key)

    def test_lost_reply_addresses_fail(self):
        people = [["Desk", "desk@example.com"], ["", "b@example.com"]]
        good = {"0x004F": {"size": 1, "sha256": compare._entry_hashes(people, True)[0]}, "0x0050": "Desk; b@example.com"}
        expected = expect(pst={"0x004F": {"people": people}, "0x0050": "Desk; b@example.com"})
        self.assertEqual([], compare_pst(note(props=good), expected))
        self.assertEqual(["pst.0x004F", "pst.0x0050"], compare_pst(note(), expected))
        expected["pst"]["0x004F"] = {"people": people[:1]}
        self.assertEqual(["pst.0x004F"], compare_pst(note(props=good), expected))

    def test_values_that_follow_from_others_are_compared(self):
        for key, right, wrong in (("0x001A", "IPM.Note", "IPM.Post"), ("0x0E1D", "Hello", "Hell"), ("0x0E04", "Bo", ""),
                                  ("0x0026", 0, 1), ("0x1016", 1, 3)):
            self.assertEqual([], compare_pst(note(props={key: right}), NOTE), key)
            self.assertEqual(["pst." + key], compare_pst(note(props={key: wrong}), NOTE), key)

    def test_stored_headers_are_compared(self):
        raw = "Subject: Hello\r\nX-A:  1\r\n 2\r\n"
        expected = expect(pst={"0x007D": {"headersSha256": compare.headers_hash(raw.encode())}})
        self.assertEqual([], compare_pst(note(props={"0x007D": raw}), expected))
        for wrong in (raw.replace("  1", " 1"), raw.replace("X-A", "X-B"), raw + "Bcc: c@example.com\r\n", "", None):
            self.assertEqual(["pst.0x007D"], compare_pst(note(props={"0x007D": wrong}), expected), wrong)

    def test_a_stored_header_block_fails_by_field_when_the_fields_are_known(self):
        raw = "Received: a\r\nReceived: b\r\nSubject: Hello\r\nX-A:  1\r\n 2\r\nX-Mozilla-Status: 0001\r\n"
        stored = {"headersSha256": compare.headers_hash(raw.encode()), "fields": compare.header_fields(raw.encode())}
        expected = expect(pst={"0x007D": stored})
        self.assertEqual([], compare_pst(note(props={"0x007D": raw}), expected))
        for wrong, failed in ((raw.replace("  1", " 1"), ["x-a"]), (raw.replace("X-A", "x-a"), ["x-a"]), (raw.replace("X-A", "X-B"), ["x-a", "x-b"]),
                              (raw + "Bcc: c@example.com\r\n", ["bcc"]), (raw.replace("Received: b\r\n", ""), ["received"]),
                              (raw.replace("ed: b", "ed: c"), ["received"]),
                              ("Subject: Hello\r\n" + raw.replace("Subject: Hello\r\n", ""), ["order"]),
                              ("Received: b\r\nReceived: a\r\n" + raw[26:], ["received"])):
            self.assertEqual([f"pst.0x007D[{name}]" for name in failed], compare_pst(note(props={"0x007D": wrong}), expected), wrong)
        for none in ("", None):
            self.assertEqual(["pst.0x007D"], compare_pst(note(props={"0x007D": none}), expected))

    def test_a_mail_without_fields_names_every_added_one(self):
        expected = expect(pst={"0x007D": {"fields": []}})
        self.assertEqual([], compare_pst(note(), expected))
        self.assertEqual(["pst.0x007D[mime-version]"], compare_pst(note(props={"0x007D": "MIME-Version: 1.0\r\n"}), expected))
        self.assertEqual(["pst.0x007D"], compare_pst(note(props={"0x007D": ""}), expected))

    def test_other_properties_of_recipients_and_attachments_are_compared(self):
        message = note()
        entry = {"size": 1, "sha256": sha(compare.one_off_entry("Bo", "bo@example.org", 0x9001))}
        right = {"0x0C15": 1, "0x3001": "Bo", "0x3003": "bo@example.org", "0x5FF6": "Bo", "0x0FFF": entry, "0x67F2": 9}
        message["recipients"][0]["props"] = right
        self.assertEqual([], compare_pst(message, NOTE))
        for key, wrong in (("0x5FF6", "Bob"), ("0x3003", "b@example.org"), ("0x9999", 1), ("0x0C15", 2),
                           ("0x0FFF", {"size": 1, "sha256": sha(b"")})):
            message["recipients"][0]["props"] = {**right, key: wrong}
            self.assertEqual([f"pst.recipients[0].{key}"], compare_pst(message, NOTE))
        for key, wrong in (("0x3712", "x@example.com"), ("0x3705", 6), ("0x3703", ".exe"), ("0x3001", "b.bin"), ("0x3007", "1"), ("0x3008", "1")):
            message = note()
            message["attachments"][0]["props"][key] = wrong
            self.assertEqual([f"pst.attachments[0].{key}"], compare_pst(message, NOTE))

    def test_changed_fields_of_an_inline_picture_are_reported(self):
        listed = [{"name": "a.bin", "mimeType": "image/png", "contentId": "a@example.com", "location": "a.png",
                   "flags": 4, "hidden": True, "charset": "utf-8", "created": "1", "modified": "2", "sha256": sha(b"\0\1\2\3")}]
        message = note()
        props = {"0x3707": "a.bin", "0x370E": "image/png", "0x3712": "a@example.com", "0x3713": "a.png", "0x3714": 4,
                 "0x7FFE": True, "0x371B": "utf-8", "0x3007": "1", "0x3008": "2"}
        message["attachments"][0]["props"] = props
        self.assertEqual([], compare_pst(message, expect(attachments=listed)))
        for field, key in compare.ATTACHMENT_FIELDS.items():
            message["attachments"][0]["props"] = {k: v for k, v in props.items() if k != key}
            self.assertEqual([f"pst.attachments[0].{field}"], compare_pst(message, expect(attachments=listed)))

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
        self.assertEqual(["pst.attachments[0].hidden"],
                         compare_pst(with_attachment(props={"0x3707": "a.bin", "0x7FFE": True}), NOTE))

    def test_attached_mail_must_stay_a_message(self):
        expected = expect(attachments=[{"name": None, "message": expect(pst={"0x0037": "Inner"})}])
        inner = {"method": 5, "props": {}, "message": note(props={"0x0037": "Inner"})}
        self.assertEqual([], compare_pst(note(attachments=[inner]), expected))
        inner["message"]["props"]["0x0037"] = "Other"
        self.assertEqual(["pst.attachments[0].message.0x0037"], compare_pst(note(attachments=[inner]), expected))
        self.assertEqual(["pst.attachments[0].name", "pst.attachments[0].message"], compare_pst(note(), expected))
        inner["message"] = {"error": "bad"}
        self.assertEqual(["unverified:pst.attachments[0].message"], compare_pst(note(attachments=[inner]), expected))

    def test_recoverable_text_may_be_anywhere_in_the_message(self):
        expected = {"recoverable": ["Long subject in full", "second@example.org"]}
        headers = "Subject: =?utf-8?Q?Long_subject?=\r\n =?utf-8?Q?_in_full?=\r\nFrom: a@example.org,\r\n second@example.org\r\n"
        expected = expect(pst={"0x007D": {"headersSha256": compare.headers_hash(headers.encode())}}, **expected)
        self.assertEqual([], compare_pst(note(props={"0x007D": headers}), expected))
        self.assertEqual(["pst.0x007D", "pst.recoverable[0]", "pst.recoverable[1]"], compare_pst(note(), expected))

    def test_recoverable_text_may_be_inside_a_stored_file(self):
        # The dump has only hashes of files, so the expectation names the file that holds the text.
        expected = expect(recoverable=[{"text": "Room 7", "orFile": sha(b"\0\1\2\3")}], attachments=None, visible=None)
        self.assertEqual([], compare_pst(note(), expected))
        self.assertEqual(["pst.recoverable[0]"], compare_pst(note(attachments=[]), expected))
        expected["pst"]["0x1000"] = "In Room 7"
        self.assertEqual([], compare_pst(note(attachments=[], props={"0x1000": "In Room 7"}), expected))

    def test_pending_native_check_is_listed_and_fails_only_in_release(self):
        expected = expect(pst={"0x0037": {"value": "Hello there", "pendingNative": True}},
                          pendingActual={"pst.0x0037": "Hello"})
        self.assertEqual([], compare_pst(note(), expected))
        self.assertEqual(["pending-native:pst.0x0037"], compare_pst(note(), expected, "release"))
        checks = compare.check_pst(note(), expected)
        self.assertEqual(["pst.0x0037"], compare.judge(checks, [], "development", None, expected["pendingActual"]).pending)

    def test_pending_check_with_another_value_than_the_recorded_one_fails(self):
        expected = expect(pst={"0x0037": {"value": "Hello there", "pendingNative": True}},
                          pendingActual={"pst.0x0037": "Hello"})
        for value in ("Hell", None):
            self.assertEqual(["changed-pending:pst.0x0037"], compare_pst(note(props={"0x0037": value}), expected))
        self.assertEqual(["changed-pending:pst.0x0037", "pending-native:pst.0x0037"],
                         compare_pst(note(props={"0x0037": "Hell"}), expected, "release"))
        # Also when it becomes what we hope for: then the evidence and the record must be looked at again.
        self.assertEqual(["changed-pending:pst.0x0037"], compare_pst(note(props={"0x0037": "Hello there"}), expected))

    def test_pending_check_without_a_recorded_value_fails(self):
        pending = {"0x0037": {"value": "Hello", "pendingNative": True}}
        self.assertEqual(["unrecorded-pending:pst.0x0037"], compare_pst(note(), expect(pst=pending)))
        self.assertEqual(["not-run:pst.0x0036"], compare_pst(note(), expect(pendingActual={"pst.0x0036": 1})))

    def test_pending_native_is_not_a_pass_even_when_the_value_matches(self):
        expected = expect(pst={"0x0037": {"value": "Hello", "pendingNative": True}}, pendingActual={"pst.0x0037": "Hello"})
        self.assertEqual(["pending-native:pst.0x0037"], compare_pst(note(), expected, "release"))

    def test_pending_attachments_whole_or_in_part(self):
        listed = [{"name": "b.bin", "sha256": sha(b"")}]
        expected = expect(attachments={"value": listed, "pendingNative": True},
                          pendingActual={"pst.attachments[0].name": "a.bin",
                                         "pst.attachments[0].content": sha(b"\0\1\2\3")})
        self.assertEqual([], compare_pst(note(), expected))
        lost = compare_pst(note(attachments=[]), expected)
        self.assertEqual(["unrecorded-pending:pst.attachments[0]", "not-run:pst.attachments[0].name",
                          "not-run:pst.attachments[0].content"], lost)
        listed[0]["name"] = {"value": "b.bin", "pendingNative": True}
        self.assertEqual(["pst.attachments[0].content"], compare_pst(
            note(), expect(attachments=listed, pendingActual={"pst.attachments[0].name": "a.bin"})))

    def test_known_failure_with_the_time_of_the_run(self):
        window = (compare.filetime(1_700_000_000), compare.filetime(1_700_000_010))
        inside, outside = str(compare.filetime(1_700_000_005)), str(compare.filetime(1_700_000_011))
        entry = known("pst.0x0039", "absent", {"runTime": True})
        for value, verdict in ((inside, []), (outside, ["changed:pst.0x0039"]), ("nonsense", ["changed:pst.0x0039"])):
            checks = compare.check_pst(complete(note(props={"0x0039": value})), expect(pst={"0x0039": "absent"}))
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
                         compare_pst(empty, expect(pst={"0x1013": "absent"}, visible=None)))
        self.assertEqual([], compare_pst(empty, expect(pst={"0x0037": "", "0x1013": ""}, visible=None)))

    def test_a_message_error_is_unverified_and_a_notice_is_not(self):
        self.assertEqual(["unverified:pst.readable"], compare_pst(note(error="bad"), NOTE))
        self.assertEqual([], compare_pst(note(notices=["Missing Sub-Node Tree on message"]), NOTE))

    def test_a_report_shows_its_report_text(self):
        expected = expect(**{"class": "REPORT.IPM.Note.NDR"}, pst={"0x1000": "Not delivered"}, visible=["Not delivered"])
        report = note(**{"class": "REPORT.IPM.Note.NDR"}, props={"0x1001": "Not delivered"})
        self.assertEqual(["pst.0x1000", "pst.visible"], compare_pst(report, expected))  # Two different texts.
        del report["props"]["0x1000"]
        self.assertEqual([], compare_pst(report, expected))

    def test_what_only_a_client_can_show_is_pending(self):
        self.assertEqual(["pending-native:pst.native[0]"],
                         compare_pst(note(), expect(native=["The signature is valid"]), "release"))

    def test_named_property_guid_case_and_braces(self):
        key = "{00020329-0000-0000-C000-000000000046}:Keywords"
        dump = note(props={"00020329-0000-0000-c000-000000000046:Keywords": ["Work"]})
        self.assertEqual([], compare_pst(dump, expect(pst={key: ["Work"]})))
        self.assertEqual(["pst." + key], compare_pst(dump, expect(pst={key: ["Home"]})))

    def test_unknown_expectation_is_refused(self):
        for bad in ({"visibel": []}, {"mbox": {"heeders": {}}}, {"attachments": [{"nmae": "x"}]},
                    {"knownFailures": [{"check": "x"}]}):
            with self.assertRaises(ValueError):
                compare_pst(note(), bad)


class Completeness(unittest.TestCase):
    def test_every_core_fact_must_be_stated(self):
        core = {key: "absent" for key in compare.CORE_PROPERTIES}
        core["0x0E07"] = {"mask": compare.CORE_MASK, "value": 1}
        inner = {"class": "IPM.Note", "pst": core, "visible": [], "recipients": [], "attachments": []}
        file = {**dict.fromkeys(compare.CORE_ATTACHMENT, "absent"), "sha256": sha(b"")}
        expected = {**inner, "description": "x", "outcome": "complete", "recoverable": [], "knownFailures": [],
                    "attachments": [file, {"name": "x", "flags": "absent", "hidden": "absent", "message": inner}],
                    "mbox": {"headers": {}, "structure": "text/plain", "parts": [], "state": {}}}
        compare.require_complete(expected)

        def without(value, *path):
            changed = copy.deepcopy(value)
            target = changed
            for step in path[:-1]:
                target = target[step]
            del target[path[-1]]
            return changed
        paths = [(key,) for key in expected] + [("pst", key) for key in core] + [("mbox", key) for key in expected["mbox"]]
        paths += [("attachments", 0, key) for key in file] + [("attachments", 1, "flags")]
        paths += [("attachments", 1, "message", "pst", key) for key in core]
        for path in paths:
            with self.assertRaises(ValueError, msg=path):
                compare.require_complete(without(expected, *path))
        expected["pst"] = dict(core, **{"0x0E07": {"mask": 1, "value": 1}})
        with self.assertRaises(ValueError):
            compare.require_complete(expected)


class LostProperties(unittest.TestCase):
    """A property whose value follows from other facts must also be there."""

    def lost(self, expected=NOTE, **changes):
        return compare.compare_pst(complete(note(**changes)), expected)

    def test_a_complete_message_passes(self):
        self.assertEqual([], self.lost())

    def test_a_removed_derived_property_of_the_message(self):
        author = expect(pst={"0x0065": "a@example.com", "0x0C1F": "a@example.com"})
        full = {"0x0065": "a@example.com", "0x0C1F": "a@example.com", "0x0064": "SMTP", "0x0C1E": "SMTP"}
        self.assertEqual([], self.lost(author, props=full))
        for key in ("0x001A", "0x0064", "0x0C1E", "0x0E04", "0x0E1D"):
            message = complete(note(props=full))
            del message["props"][key]
            self.assertEqual([f"pst.{key}"], compare.compare_pst(message, author))

    def test_a_message_without_author_has_no_address_type(self):
        nobody = expect(pst={"0x0065": "absent", "0x0C1F": "absent"})
        self.assertEqual([], self.lost(nobody))
        self.assertEqual(["pst.0x0064", "pst.0x0C1E"], self.lost(nobody, props={"0x0064": "SMTP", "0x0C1E": "SMTP"}))

    def test_a_removed_derived_property_of_a_recipient_or_an_attachment(self):
        for part, name, keys in (("recipients", "recipients[0]", ("0x0C15", "0x0FFF", "0x3001", "0x3002", "0x3003")),
                                 ("attachments", "attachments[0]", ("0x3001", "0x3703", "0x3704", "0x3705"))):
            for key in keys:
                message = complete(note())
                del message[part][0]["props"][key]
                self.assertEqual([f"pst.{name}.{key}"], compare.compare_pst(message, NOTE))

    def test_a_made_up_name_is_marked_and_no_other_one_is(self):
        def marked(value):
            message = complete(note())
            message["attachments"][0]["props"][compare.MADE_UP_NAME] = value
            return message
        lost, name = [f"pst.attachments[0].{compare.MADE_UP_NAME}"], NOTE["attachments"][0]["name"]
        ours = expect(attachments=[dict(NOTE["attachments"][0], nameMadeUp=True)])
        self.assertEqual([], compare.compare_pst(marked(name), ours))
        self.assertEqual(lost, compare.compare_pst(complete(note()), ours), "a made-up name must be marked")
        self.assertEqual(lost, compare.compare_pst(marked("other.bin"), ours), "the mark must be this name")
        self.assertEqual(lost, compare.compare_pst(marked(name), NOTE), "a name of the sender may not be claimed")

    def test_what_may_be_absent_is_named_and_still_compared(self):
        self.assertEqual({"message", "recipient", "attached mail"}, set(compare.MAY_BE_ABSENT))
        for key, value in (("0x0026", 1), ("0x0E17", 1), ("0x1080", 261), ("0x1016", 2),
                           ("{00062008-0000-0000-C000-000000000046}:0x8510", 99999)):
            self.assertIn(key, compare.MAY_BE_ABSENT["message"])
            self.assertEqual([f"pst.{key}"], self.lost(props={key: value}))
        for key, value in (("0x0FFE", 1), ("0x3900", 1), ("0x5FFD", 3), ("0x5FFF", 1), ("0x5FF6", "Al")):
            self.assertIn(key, compare.MAY_BE_ABSENT["recipient"])
            message = complete(note())
            message["recipients"][0]["props"][key] = value
            self.assertEqual([f"pst.recipients[0].{key}"], compare.compare_pst(message, NOTE))

    def test_every_flag_that_carries_information_is_compared(self):
        expected = expect(pst={"0x0E07": {"mask": compare.CORE_MASK, "value": 17}})
        self.assertEqual([], self.lost(expected))
        for flags in (16, 1, 17 | 4, 17 | 8, 17 | 32):
            self.assertEqual(["pst.0x0E07"], self.lost(expected, props={"0x0E07": flags}), flags)

    def test_the_code_page_is_one_of_the_stated_ones(self):
        expected = expect(pst={"0x3FDE": {"anyOf": [65001, 28591]}})
        for value, failed in ((65001, []), (28591, []), (1255, ["pst.0x3FDE"])):
            self.assertEqual(failed, self.lost(expected, props={"0x3FDE": value}))
        self.assertEqual(["pst.0x3FDE"], self.lost(expected))


class ChangesByOutlook(unittest.TestCase):
    """Fixtures that Outlook made from a case: outlookChange replaces the value of one check."""

    def test_text_that_became_a_file_is_a_difference_and_not_unreadable(self):
        """A file has no character set, so its bytes are compared."""
        head = b'Content-Type: multipart/mixed; boundary="b"\r\n\r\n--b\r\nContent-Type: text/plain'
        original = head + b"; charset=iso-8859-1\r\n\r\nbl\xe5b\xe6r\r\n--b--\r\n"
        result = head + b'\r\nContent-Disposition: attachment; filename="a.txt"\r\n\r\nbl\xe5b\xe6r\r\n--b--\r\n'
        checks = {c.id: c for c in compare.check_mbox(original, result, {})}
        self.assertEqual(("fail", sha(b"bl\xe5b\xe6r")),
                         (checks["mbox.parts[0].content"].status, checks["mbox.parts[0].content"].actual))
        self.assertEqual("unverified", {c.id: c.status for c in compare.check_mbox(
            original, head + b"\r\n\r\nbl\xe5b\xe6r\r\n--b--\r\n", {})}["mbox.parts[0].content"])

    def apply(self, *changes):
        checks = [compare.Check("a", "fail", "source", "stored"), compare.Check("b", "pass", "same", "same"),
                  compare.Check("c", "pending", "source", "stored"), compare.Check("d", "unverified", "x", "bad")]
        found, unused = compare.apply_changes(checks, [{"check": c, "value": v, "reason": "x"} for c, v in changes])
        return {check.id: check.status for check in found}, unused

    def test_the_value_that_outlook_stored_is_expected_instead(self):
        self.assertEqual(({"a": "pass", "b": "pass", "c": "pass", "d": "unverified"}, []),
                         self.apply(("a", "stored"), ("c", "stored")))

    def test_another_value_than_outlook_stored_is_our_loss(self):
        self.assertEqual("fail", self.apply(("a", "other"))[0]["a"])
        self.assertEqual("fail", self.apply(("b", "other"))[0]["b"])

    def test_a_change_that_changes_nothing_is_reported(self):
        for name, value in (("a", "source"), ("b", "same"), ("d", "bad"), ("unknown", "x")):
            self.assertEqual([name], self.apply((name, value))[1])

    def test_a_change_cannot_be_the_time_of_the_run(self):
        now = str(compare.filetime(time.time()))
        for value in ({"runTime": True}, [{"runTime": True}]):
            with self.assertRaises(ValueError):
                compare.apply_changes([compare.Check("a", "fail", "absent", now)],
                                      [{"check": "a", "value": value, "reason": "x"}])

    def test_a_change_needs_a_reason_and_stands_once(self):
        for changes in ([{"check": "a", "value": 1}], [{"check": "a", "value": 1, "reason": ""}],
                        [{"check": "a", "value": 1, "reason": "x"}] * 2):
            with self.assertRaises(ValueError):
                compare.apply_changes([], changes)


class DeletedMail(unittest.TestCase):
    EXPECTED = {"description": "x", "outcome": "complete", "deleted": True, "match": {}}

    def test_it_must_not_come_back(self):
        self.assertEqual(["pass"], [c.status for c in compare.check_pst(None, self.EXPECTED)])
        self.assertEqual(["fail"], [c.status for c in compare.check_pst({"props": {}}, self.EXPECTED)])
        self.assertEqual(["pass"], [c.status for c in compare.check_mbox(None, None, self.EXPECTED)])
        self.assertEqual(["fail"], [c.status for c in compare.check_mbox(None, b"\r\n", self.EXPECTED)])

    def test_nothing_else_is_stated(self):
        compare.require_complete(self.EXPECTED)
        with self.assertRaises(ValueError):
            compare.require_complete({**self.EXPECTED, "class": "IPM.Note"})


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
