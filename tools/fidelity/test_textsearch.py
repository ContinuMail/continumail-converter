# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""The rule of textsearch.py against what Outlook 16, Thunderbird 162 and Thunderbird 153.9 found (text_hits.json)."""

import json
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE)]

import textsearch

PROGRAMS = ("thunderbird 162", "thunderbird 153.9", "outlook 16")
HITS = json.loads((HERE / "text_hits.json").read_text("utf-8"))


def stored(raw):
    """The values that Outlook had. All these mails have one plain author."""
    found = dict(textsearch.fields(raw))
    author = textsearch.unfold(found["from"])
    name, _, address = author.rpartition("<")
    address = address.rstrip(">")
    subject = found["subject"].rstrip("\r\n")[1:].replace("\r\n", "")
    return {"subject": textsearch.decode(subject) if "=?" in subject else subject, "name": textsearch.decode(name).strip().strip('"') or address, "address": address}


class Measured(unittest.TestCase):
    def check(self, term, mails, found):
        certain = 0
        for key, raw in mails.items():
            if textsearch.answer_is_certain(term, raw, stored(raw)):
                certain += 1
                self.assertEqual(1, len({key in hits for hits in found}), (term, key))
        return certain

    def test_all_programs_agree_where_the_answer_is_certain(self):
        mails = {name: head.encode() + b"\r\n" for name, head in HITS["mails"].items()}
        certain = with_outlook = 0
        for search in HITS["searches"]:
            term = search["field"], search["operator"], search["text"]
            if textsearch.measured(*term):
                found = [set(search[p]) for p in PROGRAMS if search[p] is not None]
                with_outlook += len(found) == 3
                certain += self.check(term, mails, found)
        self.assertEqual(20, with_outlook)
        self.assertGreater(certain, 2000)

    def test_all_programs_agree_about_letters(self):
        mails = {n: b"From: Anna <anna@example.com>\r\nSubject: " + text.encode() + b"\r\n\r\n" for n, text in enumerate(HITS["letters"]["subjects"])}
        certain = 0
        for search in HITS["letters"]["hits"]:
            if textsearch.measured("subject", "contains", search["text"]):
                certain += self.check(("subject", "contains", search["text"]), mails, [set(search[p]) for p in PROGRAMS])
        self.assertGreater(certain, 500)

    def test_a_search_that_the_programs_answer_differently_is_not_certain(self):
        mails = [head.encode() + b"\r\n" for head in HITS["mails"].values()]
        different = 0
        for search in HITS["searches"]:
            term = search["field"], search["operator"], search["text"]
            if textsearch.measured(*term) and len({tuple(search[p]) for p in PROGRAMS if search[p] is not None}) > 1:
                different += 1
                self.assertFalse(all(textsearch.answer_is_certain(term, raw, stored(raw)) for raw in mails), term)
        self.assertGreater(different, 5)


if __name__ == "__main__":
    unittest.main()
