# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests of outgoing.py: every stored value of the views in a real run is changed, one at a time, and each must be found.

It needs the two tools of run.py, as test_mutations.py does.
"""

import base64
import copy
import tempfile
import unittest
from pathlib import Path

import programs

import outgoing


class Damage(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory(prefix="outgoing-", ignore_cleanup_errors=True)
        cls.addClassCleanup(cls.temp.cleanup)
        cls.wrong, cls.dump = outgoing.run_all(*programs.both(), Path(cls.temp.name))
        cls.wanted = [outgoing.place(f) for f in outgoing.FOLDERS if f[2]]

    def judge(self, change):
        dump = copy.deepcopy(self.dump)
        change(dump, [m for m in dump["associatedMessages"] if m["class"] == outgoing.CLASS])
        return outgoing.judge(dump, self.wanted)

    def test_the_converter_writes_the_view_of_outlook(self):
        self.assertEqual([], self.wrong)
        self.assertEqual([], self.judge(lambda dump, views: None))

    def test_every_changed_or_missing_value_is_found(self):
        def other(value):
            if isinstance(value, dict):
                data = bytearray(base64.b64decode(value["base64"]))
                data[len(data) // 2] ^= 1
                return {**value, "base64": base64.b64encode(data).decode()}
            return value + 1 if isinstance(value, int) else str(int(value) + 600_000_000) if value.isdigit() else value + "x"
        for key in self.dump["associatedMessages"][-1]["props"]:
            if key not in ("0x0E08", "0x3007", "0x3008", "0x300B", "0x6842"):      # the size, the time and the ids are of each run
                self.assertTrue(self.judge(lambda dump, views: views[0]["props"].update({key: other(views[0]["props"][key])})), key)
            self.assertTrue(self.judge(lambda dump, views: views[0]["props"].pop(key)), key)

    def test_an_id_that_is_used_twice_is_found(self):
        for key in ("0x6842", "0x300B"):
            self.assertTrue(self.judge(lambda dump, views: views[0]["props"].update({key: views[1]["props"][key]})), key)

    def test_a_missing_an_extra_and_a_misplaced_view_are_found(self):
        self.assertTrue(self.judge(lambda dump, views: dump["associatedMessages"].remove(views[0])))
        self.assertTrue(self.judge(lambda dump, views: dump["associatedMessages"].append({**views[0], "folder": ["Local Folders", "Inbox"]})))
        self.assertTrue(self.judge(lambda dump, views: views[0].update(folder=["Local Folders", "Inbox"])))
        for folder in (("Local Folders", "Inbox"), ("Local Folders", "Sent")):
            def swap(dump, views):
                props = next(f["props"] for f in dump["folders"] if tuple(f["path"]) == folder)
                if not props.pop("0x36E0", None):
                    props["0x36E0"] = next(f["props"]["0x36E0"] for f in dump["folders"] if "0x36E0" in f["props"])
            self.assertTrue(self.judge(swap), folder)

    def test_the_two_descriptions_of_the_columns_must_agree(self):
        view = next(m for m in self.dump["associatedMessages"] if m["class"] == outgoing.CLASS)["props"]
        columns, xml = outgoing.blob(view["0x6835"]), outgoing.blob(view["0x683C"])
        self.assertEqual([], outgoing.described(columns, outgoing.xml_of(xml)))
        for old, new in ((b"<width>25<", b"<width>26<"), (b"<heading>To<", b"<heading>Size<"), (b"displayto", b"fromname"), (b"<heading>Received</heading>\r\n\t\t\t<prop>", b"<heading>Size</heading>\r\n\t\t\t<prop>")):
            self.assertIn(old, xml)
            self.assertTrue(outgoing.described(columns, outgoing.xml_of(xml.replace(old, new))), old)

    def test_any_other_change_in_the_pst_is_found(self):
        plain = outgoing.without_views(self.dump)
        for change in (lambda d: d["messages"][5]["props"].update({"0x0037": "x"}), lambda d: d["folders"][3]["props"].update({"0x36D7": 1}), lambda d: d["store"].update({"0x35DF": 1}),
                       lambda d: d["messages"].pop(), lambda d: d["associatedMessages"].append({"class": "IPM.Extra"})):
            other = copy.deepcopy(self.dump)
            change(other)
            self.assertEqual(1, len(outgoing.differences(plain, outgoing.without_views(other))))


if __name__ == "__main__":
    unittest.main()
