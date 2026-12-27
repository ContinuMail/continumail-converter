# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Damages kept originals from a real run. The check in originals.py must notice every damage.

Needs MAIL2PST_CLI and MAIL2PST_VALIDATOR, like test_mutations.py.
"""

import base64
import copy
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import compare
import originals
import programs
import run


class Originals(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tools = programs.both()
        cls.cases = run.load_cases(HERE / "cases", None)
        with tempfile.TemporaryDirectory(prefix="fidelity-") as folder:
            pipeline = run.Pipeline(*map(run.tool, tools), Path(folder))
            mbox = Path(folder) / run.FOLDER
            mbox.write_bytes(compare.join_mbox([case.original for case in cls.cases]))
            cls.messages = pipeline.dump(pipeline.convert(mbox, originals=True)[1])["messages"]
        assert not pipeline.problems, pipeline.problems

    def each(self, only=lambda message: True):
        found = [(c, m) for c, m in zip(self.cases, self.messages) if only(m)]
        self.assertTrue(found)
        for case, message in found:
            with self.subTest(case.name):
                yield case, copy.deepcopy(message)

    @staticmethod
    def holes(message):
        """True when the original has a file by its place only."""
        data = base64.b64decode(message["props"]["0x6610"]["base64"])[76:]
        numbers, i = 0, 0
        while numbers < 2:
            numbers += data[i] < 128
            i += 1
        return data[i] > 0

    def test_every_original_is_there(self):
        for case, message in self.each():
            self.assertIsNone(originals.problem(message, case.original))

    def test_another_byte_in_the_original_is_noticed(self):
        for case, message in self.each():
            at = len(case.original) // 2
            other = case.original[:at] + bytes([case.original[at] ^ 1]) + case.original[at + 1:]
            self.assertIsNotNone(originals.problem(message, other))

    def test_a_changed_line_end_is_noticed(self):
        for case, message in self.each():
            self.assertIsNotNone(originals.problem(message, case.original.replace(b"\r\n", b"\n") if b"\r\n" in case.original
                                                   else case.original.replace(b"\n", b"\r\n")))

    def test_another_file_in_the_pst_is_noticed(self):
        for case, message in self.each(self.holes):
            for file in message["attachments"]:
                if file["method"] == 5:
                    file["message"] = {**file["message"], "props": {}}
                else:
                    file["sha256"] = "0" * 64
            self.assertIsNotNone(originals.problem(message, case.original))

    def test_damage_in_the_original_of_an_attached_mail_is_noticed(self):
        """At every level, and also when it has none."""
        def damage(at):
            def change(entry):
                data = bytearray(base64.b64decode(entry["0x6610"]["base64"]))
                data[at] ^= 1
                entry["0x6610"]["base64"] = base64.b64encode(data).decode()
            return change

        for case, message in self.each(lambda m: any(originals.attached_mails(m))):
            for i in range(len(list(originals.attached_mails(message)))):
                # The check of the value, the hash of the original, and no value at all.
                for change in (damage(40), damage(50), lambda props: props.pop("0x6610")):
                    other = copy.deepcopy(message)
                    change(list(originals.attached_mails(other))[i]["props"])
                    self.assertIsNotNone(originals.problem(other, case.original))

    def test_a_missing_original_is_noticed(self):
        for case, message in self.each():
            del message["props"]["0x6610"]
            self.assertIsNotNone(originals.problem(message, case.original))

    def test_every_other_value_is_compared(self):
        for _, message in self.each():
            for name in message["props"]:
                sizes = any(originals.attached_mails(message)) and name in originals.SIZES
                if name == "0x6610" or name in originals.VOLATILE or sizes:
                    continue
                other = copy.deepcopy(message)
                other["props"][name] = "other"
                self.assertEqual([name], originals.differences(message, other))
            for i in range(len(message["attachments"])):
                other = copy.deepcopy(message)
                other["attachments"][i]["sha256"] = "other"
                self.assertEqual([f"file{i}.sha256"], originals.differences(message, other))

    def test_only_marks_of_the_mailbox_are_no_part_of_the_original(self):
        mail = b"X-Mozilla-Status: 0001\r\nX-Mozilla-Keys: a\r\n b\r\nX-Mozilla-Draft-Info: x\r\nTo: a\r\n\r\nX-Mozilla-Status: 1\r\n"
        self.assertEqual(b"X-Mozilla-Draft-Info: x\r\nTo: a\r\n\r\nX-Mozilla-Status: 1\r\n", originals.without_state(mail))


if __name__ == "__main__":
    unittest.main()
