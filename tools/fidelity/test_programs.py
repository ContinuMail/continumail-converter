# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
import os
import unittest
from unittest import mock

import programs


class Programs(unittest.TestCase):
    def test_the_reader_has_two_names(self):
        for name in ("MAIL2PST_VALIDATOR", "MAIL2PST_PST_VALIDATOR"):
            with self.subTest(name), mock.patch.dict(os.environ, {"MAIL2PST_CLI": "a", name: "b"}, clear=True):
                self.assertEqual(("a", "b"), programs.both())

    def test_without_one_the_test_is_skipped_or_fails(self):
        for have in ({}, {"MAIL2PST_CLI": "a"}, {"MAIL2PST_VALIDATOR": "b"}, {"MAIL2PST_CLI": "a", "MAIL2PST_VALIDATOR": ""}):
            with self.subTest(have), mock.patch.dict(os.environ, have, clear=True):
                self.assertRaises(unittest.SkipTest, programs.both)
                os.environ["MAIL2PST_FIDELITY_REQUIRED"] = "1"
                self.assertRaises(AssertionError, programs.both)


if __name__ == "__main__":
    unittest.main()
