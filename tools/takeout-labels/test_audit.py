# SPDX-License-Identifier: GPL-3.0-or-later
import unittest
from audit import bichon, compare, herold


class AuditTests(unittest.TestCase):
    def test_conflicting_unread_is_flagged_and_matching_terms_omitted(self):
        tables = {
            "a": bichon('static STATUS_LABELS: [\n// English\n"Opened", "Unread", "Archived",\n].into_iter()'),
            "b": herold('"en": {SystemLabelUnread: "New", SystemLabelOpened: "Opened",}'),
        }
        rows = list(compare("en|+|Unread|Starred|Draft|Opened;Archived", tables))
        self.assertEqual(rows, [dict(locale="en", role="unread", conflict=True,
                                     candidates={"a": "Unread", "b": "New"})])

    def test_regional_variant_is_only_a_suggestion(self):
        rows = list(compare("fr-CA|?|Non lus|Favoris|Brouillons|Spam",
                            {"a": {"fr": {"archived": "Archive"}}}))
        self.assertEqual(rows[0]["locale"], "fr-CA")
        self.assertFalse(rows[0]["conflict"])
