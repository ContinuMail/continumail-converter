# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
import unittest
from pathlib import Path

import signatures

CASES = Path(__file__).resolve().parent / "cases"


def mail(name):
    return (CASES / name / "input.eml").read_bytes()


class Signatures(unittest.TestCase):
    def test_the_corpus_is_good_with_both_line_ends(self):
        for name, kind in (("smime-signed", "smime"), ("smime-opaque", "smime"), ("smime-in-list", "smime"), ("pgp-signed", "pgp"), ("dkim", "dkim")):
            for data in (mail(name), mail(name).replace(b"\r\n", b"\n")):
                self.assertEqual({kind: True}, signatures.check(data), name)
        for name in ("html-only", "smime-encrypted", "pgp-encrypted", "smime-signed-encrypted"):
            self.assertEqual({}, signatures.check(mail(name)), name)

    def test_a_changed_mail_is_not_good(self):
        for name, kind, old, new in (("smime-signed", "smime", b"1,250.00", b"9,250.00"), ("pgp-signed", "pgp", b"1,250.00", b"9,250.00"),
                                     ("dkim", "dkim", b"Two  spaces", b"Two spaces"), ("dkim", "dkim", b"Subject: DKIM", b"Subject: dkim")):
            self.assertIn(old, mail(name))
            self.assertEqual({kind: False}, signatures.check(mail(name).replace(old, new)), name)

    def test_a_wrong_claim_is_found(self):
        results = [{"smime": True}, {"smime": False}, {"pgp": True}, {"dkim": True}]
        self.assertEqual([], signatures.problems({"smime": {"verified": 1, "invalidBefore": 1}, "pgp": {"cannotBeChecked": 1}, "dkim": {"cannotBeChecked": 1}}, results))
        for claims in ({"smime": {"verified": 2}}, {}, {"smime": {"verified": 1}, "pgp": {"verified": 1}}, {"smime": {"verified": 1}, "dkim": {"brokenByConversion": 1}}):
            self.assertTrue(signatures.problems(claims, results), claims)


if __name__ == "__main__":
    unittest.main()
