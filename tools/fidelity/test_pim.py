# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests of pim.py. The second class changes every stored value of a real run, one at a time, and each must be found.

It needs the two tools of run.py, as test_mutations.py does.
"""

import base64
import copy
import tempfile
import unittest
from pathlib import Path

import programs

import pim
import pim_cases
import recur


class Comparison(unittest.TestCase):
    def test_a_missing_a_wrong_and_an_unknown_property_are_found(self):
        self.assertEqual([], pim.compare_props({"a": 1}, {"a": 1, "0x0071": "9"}))
        self.assertEqual(["a", "b", "c"], [key for key, _ in pim.compare_props({"a": 1, "b": 2}, {"a": 2, "c": 3})])

    def test_true_is_not_one(self):
        self.assertTrue(pim.same(1, True))
        self.assertTrue(pim.same(False, 0))

    def test_an_optional_value_may_be_missing_but_not_wrong(self):
        self.assertEqual([], pim.compare_props({"a": pim.Maybe(1)}, {}))
        self.assertEqual(1, len(pim.compare_props({"a": pim.Maybe(1)}, {"a": 2})))

    def test_a_changed_date_has_the_values_of_its_series(self):
        self.assertEqual([], pim.compare_props({"a": 1}, {}, series={"a": 1}))
        self.assertEqual(1, len(pim.compare_props({"a": 1}, {}, series={"a": 2})))
        self.assertEqual(1, len(pim.compare_props({"a": 1}, {}, series={})))

    def test_a_known_fault_with_another_value_is_new(self):
        known = [{"differences": [["tasks", "a", "b", "old"]]}]
        self.assertEqual(([], [("tasks", "a", "b", "old")], []), pim.settle([("tasks", "a", "b", "old")], known))
        self.assertEqual(([("tasks", "a", "b", "other")], [], [("tasks", "a", "b", "old")]), pim.settle([("tasks", "a", "b", "other")], known))

    def test_a_value_that_cannot_be_read_is_a_difference(self):
        blob = {"base64": base64.b64encode(b"\x04\x30\x04\x30").decode(), "size": 4, "sha256": ""}
        self.assertIn("cannot be read", pim.same(pim.zoned("UTC", 2, 2026), blob))
        self.assertIn("cannot be read", pim.same(lambda found: found["nothing"], {}))

    def test_the_parts_of_a_split_series_must_have_the_dates_of_the_source(self):
        event = next(e for e in pim_cases.EVENTS if e["title"] == "split")
        self.assertEqual(2, len(pim.parts(event)))
        with self.assertRaises(AssertionError):
            pim.parts({**event, "parts": event["parts"][:1]})

    def test_the_clock_of_a_zone_is_compared_for_the_whole_year(self):
        # Central Europe, but the summer begins two weeks too early.
        rule = (2, 2026, -60, 0, -60, (0, 10, 0, 5, 3, 0, 0, 0), (0, 3, 0, 5, 2, 0, 0, 0))
        self.assertIsNone(pim.clocks((rule,), "Europe/Copenhagen", 2026))
        self.assertIn("2026-03-15", pim.clocks(((*rule[:6], (0, 3, 0, 3, 2, 0, 0, 0)),), "Europe/Copenhagen", 2026))

    def test_every_case_has_its_own_title(self):
        titles = [i.get("title") or i.get("name") for kind in pim_cases.KINDS.values() for key in ("events", "tasks", "cards", "lists", "searches") for i in kind.get(key, [])]
        self.assertEqual(len(titles), len(set(titles)))


def changed(value):
    """Another value of the same kind."""
    if isinstance(value, bool):
        return not value
    if isinstance(value, (int, float)):
        return value + 1
    if isinstance(value, str):
        return str(int(value) + 864_000_000_000) if value.isdigit() and len(value) > 12 else value + "x"     # a time moves by a day
    if isinstance(value, list):
        return value[:-1]
    if isinstance(value, dict) and value.get("base64"):
        data = base64.b64decode(value["base64"])
        return {"size": len(data) - 1, "sha256": "0" * 64, "base64": base64.b64encode(data[:-1]).decode()}
    return "x"


class EveryValue(unittest.TestCase):
    # Not one value, but a rule: Windows' own name of a zone behind its number, and a number that only has to be there.
    LOOSE = {pim.APPOINTMENT(0x8234), "0x6847"}

    @classmethod
    def setUpClass(cls):
        cls.folder = tempfile.TemporaryDirectory(prefix="pim-", ignore_cleanup_errors=True)
        runner, cls.dumps = pim.tools.Tools(*programs.both()), {}
        for kind, cases in pim_cases.KINDS.items():
            work = Path(cls.folder.name) / kind
            pim.write_profile(kind, cases, work / "profile")
            _, _, (pst,) = runner.convert(work / "convert", profile=work / "profile")
            cls.dumps[kind], _ = runner.dump(pst, work / "read")

    @classmethod
    def tearDownClass(cls):
        cls.folder.cleanup()

    def test_each_change_of_a_stored_value_is_found(self):
        missed, count = set(), 0
        for kind, cases in pim_cases.KINDS.items():
            dump = self.dumps[kind]
            items = dump["searchItems"] if kind == "searches" else dump["messages"]
            for expected in pim.expected_items(kind, cases, dump):
                found = [m for m in items if pim.subject(m["props"].get("0x0037")) == expected["title"]]
                found = found if not expected.get("at") else [m for m in found if m["props"][expected["at"]] == expected["props"][expected["at"]]]
                before = pim.compare_item(expected, found[0])
                for path, bag in bags(found[0]):
                    for key in list(bag):
                        if key in pim.NOT_COMPARED or key in self.LOOSE:
                            continue
                        count += 1
                        kept = bag[key]
                        bag[key] = changed(kept)
                        if pim.compare_item(expected, found[0]) == before:
                            missed.add((kind, path, key))
                        del bag[key]
                        bag["0xFFFF"] = 1
                        self.assertNotEqual(before, pim.compare_item(expected, found[0]), "an unknown property was not found")
                        del bag["0xFFFF"]
                        bag[key] = kept
        self.assertEqual(set(), missed)
        self.assertGreater(count, 3000)

    def test_a_missing_and_an_extra_item_are_found(self):
        for kind, cases in pim_cases.KINDS.items():
            dump, name = copy.deepcopy(self.dumps[kind]), "searchItems" if kind == "searches" else "messages"
            before = set(pim.judge(kind, cases, dump))
            last = dump[name].pop()
            self.assertTrue(set(pim.judge(kind, cases, dump)) - before)
            dump[name] += [last, last]
            self.assertTrue(set(pim.judge(kind, cases, dump)) - before)


def bags(item, path=""):
    """All property lists of an item, with those of its people, its files and the items inside."""
    yield path, item["props"]
    for kind in ("recipients", "attachments"):
        for row in item[kind]:
            yield path + kind, row["props"]
            if row.get("message"):
                yield from bags(row["message"], path + "inside ")


if __name__ == "__main__":
    unittest.main()
