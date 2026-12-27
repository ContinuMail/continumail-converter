# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""A profile in which Thunderbird 162 keeps every mail in a file of its own, judged without the converter's own code."""
import json
import os
import subprocess
import tempfile
import unittest
import zipfile
from pathlib import Path

import programs

CLI, VALIDATOR = programs.named()
PROFILE = Path(__file__).resolve().parents[2] / "fixtures" / "thunderbird-maildir" / "profile.zip"
KEYWORDS = "{00020329-0000-0000-c000-000000000046}:Keywords"
ARCHIVE = "maria.example.com/Archive"
PLAIN = (False, False, None, ())
# What Thunderbird showed: read, star, last action, tags. The rest of the 16 mails in this folder have nothing.
SHOWN = {"M1": (True, False, None, ()), "M2": (False, True, None, ()), "M3": (False, False, 102, ()), "M4": (False, False, 104, ()),
         "M5": (False, False, None, ("Important", "custom")), "M13": (True, False, None, ()), "M16": (True, False, None, ("Work",))}


def mail(subject, message_id):
    return f"From: a@example.com\r\nSubject: {subject}\r\nMessage-ID: {message_id}\r\n\r\nText\r\n".encode()


@unittest.skipUnless((CLI and VALIDATOR) or os.environ.get("MAIL2PST_FIDELITY_REQUIRED"), programs.NEEDED)
class Maildir(unittest.TestCase):
    def convert(self, change=lambda archive: None):
        """(exit code, {issue: count}, [(folder, subject, state)])"""
        with tempfile.TemporaryDirectory(prefix="fidelity-") as work:
            work = Path(work)
            with zipfile.ZipFile(PROFILE) as packed:
                packed.extractall(work / "profile")
            change(work / "profile" / "Mail" / ARCHIVE)
            run = subprocess.run([CLI, "convert", "--profile", str(work / "profile"), "--output", str(work / "out")], capture_output=True, check=False)
            issues = {i["code"]: i["count"] for i in json.loads(run.stdout.decode("utf-8").splitlines()[-1])["issues"]}
            pst, = (work / "out").rglob("*.pst")
            dump = json.loads(subprocess.run([VALIDATOR, "--dump", str(pst)], capture_output=True, check=True).stdout)
        found = []
        for message in dump["messages"]:
            props = message["props"]
            state = (bool(props.get("0x0E07", 0) & 1), props.get("0x1090") == 2, props.get("0x1081"), tuple(props.get(KEYWORDS, ())))
            found.append(("/".join(message["folder"]), props["0x0037"].removeprefix("\x01\x01"), state))     # Outlook puts the length of "Re: " before it
        return run.returncode, issues, found

    def archive(self, found):
        return sorted((subject, state) for folder, subject, state in found if folder == ARCHIVE)

    @classmethod
    def setUpClass(cls):
        names = ["M0", "M1", "M2", "M3", "M4", "M5", "M6", "M7", "M11", "M12", "M13", "M14", "M15", "M16", "M17"]
        cls.wanted = sorted([(name, SHOWN.get(name, PLAIN)) for name in names] + [("M13", PLAIN)])       # two mails with one Message-ID

    def test_every_mail_has_the_state_that_thunderbird_shows(self):
        code, issues, found = self.convert()
        self.assertEqual((3, 23), (code, len(found)))       # one tag has no name in this profile
        self.assertEqual({"category-name-unverified", "category-color-approximated"}, set(issues))
        self.assertEqual(self.wanted, self.archive(found))

    def test_a_missing_mail_is_not_hidden_by_a_file_that_is_not_listed(self):
        for message_id in ("<new@example.com>", ""):
            def change(archive):
                gone, = (archive / "cur").glob("*Q19.*")
                self.assertNotIn(b"\nmessage-id:", gone.read_bytes().lower())
                self.subject = next(line[9:].decode() for line in gone.read_bytes().splitlines() if line.startswith(b"Subject: "))
                gone.unlink()
                (archive / "cur" / "1900000000.eml").write_bytes(mail("new", message_id))
            with self.subTest(message_id):
                code, issues, found = self.convert(change)
                self.assertEqual((4, 1, 1), (code, issues.get("mail-not-on-this-computer"), issues.get("unindexed-mail-kept")))
                rest = [m for m in self.wanted if m[0] != self.subject]
                self.assertEqual(sorted([*rest, ("new", PLAIN)]), self.archive(found))

    def test_a_file_that_is_not_listed_takes_no_state_from_another(self):
        def change(archive):
            starred, = [f for f in (archive / "cur").iterdir() if b"\nSubject: M2\r" in f.read_bytes()]
            message_id = next(line[12:].decode() for line in starred.read_bytes().splitlines() if line.lower().startswith(b"message-id: "))
            (archive / "new").mkdir()
            for place in ("cur", "new"):
                (archive / place / "1900000000.eml").write_bytes(mail(place, message_id))
        code, issues, found = self.convert(change)
        self.assertEqual((3, 2), (code, issues.get("unindexed-mail-kept")))
        self.assertEqual(sorted([*self.wanted, ("cur", PLAIN), ("new", PLAIN)]), self.archive(found))

    def test_files_in_other_places_are_counted(self):
        def change(archive):
            (archive / "tmp").mkdir(exist_ok=True)
            (archive / "tmp" / "1.eml").write_bytes(mail("unfinished", "<u@example.com>"))
        code, issues, found = self.convert(change)
        self.assertEqual((4, 1), (code, issues.get("maildir-file-not-read")))
        self.assertEqual(self.wanted, self.archive(found))


if __name__ == "__main__":
    unittest.main()
