# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests of the fuzzer that need no converter. `fuzz.py selftest` tests the oracle with one."""

import argparse
import base64
import datetime
import json
import shutil
import struct
import tempfile
import threading
import unittest
from pathlib import Path
from unittest import mock

import fuzz
import gen
import judge
import mailgen
import pimgen
import pipeline
import recur
import shrink


class Tools:
    """Programs that are never started."""

    def __init__(self):
        self.digest = "one"

    def state(self):
        return self.digest


def finding(**more):
    return {"kind": "silent-loss", "check": "mail.x", "change": "different", "item": "m1x", "features": ["file"], "expected": "a", "actual": "b", "key": "silent-loss|mail.x|different", "known": None, **more}


def result(*findings, **more):
    return {"findings": list(findings), "passed": {"mail.x": 1}, "notRun": {}, "excused": {}, "issues": {}, "outcome": "complete", "seconds": 0, "memory": 0, **more}


class Runner(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.state, self.tools = Path(folder.name) / "state", Tools()

    def batch(self, judge, cases=3, **more):
        args = argparse.Namespace(state=self.state, revision="r1", family=None, seed=None, cases=cases, minutes=1, jobs=2, limit_mb=100, reserve_gb=0, shrink_minutes=0.1)
        vars(args).update(more)
        with mock.patch.object(fuzz, "judge_case", judge), mock.patch.object(fuzz, "bundle", lambda *a: None), mock.patch("signal.signal"):
            code = fuzz.Batch(args, self.tools).go()
        return code, json.loads((self.state / "summary.json").read_text("utf-8"))

    def test_nothing_found_is_clean(self):
        code, summary = self.batch(lambda *a: (None, result()))
        self.assertEqual((0, "clean", 3), (code, summary["status"], summary["lastRun"]["cases"]))

    def test_a_new_finding_is_reported(self):
        code, summary = self.batch(lambda *a: (None, result(finding())))
        self.assertEqual((1, "findings", 1), (code, summary["status"], len(summary["findings"])))

    def test_a_known_finding_is_shown_and_is_no_alarm(self):
        code, summary = self.batch(lambda *a: (None, result(finding(known="C1"))))
        self.assertEqual((0, "clean", 1), (code, summary["status"], len(summary["findings"])))

    def test_a_fault_of_the_fuzzer_is_never_a_pass(self):
        def broken(*a):
            raise RuntimeError("made by the test")
        code, summary = self.batch(broken)
        self.assertEqual((2, "incomplete", "own-fault"), (code, summary["status"], summary["lastRun"]["endedBy"]))

    def test_programs_that_change_during_a_run_void_it(self):
        def judge(*a):
            self.tools.digest = "two"
            return None, result(finding())
        code, summary = self.batch(judge)
        self.assertEqual((2, "incomplete", {}), (code, summary["status"], summary["findings"]))

    def test_the_disk_limit_makes_the_run_incomplete(self):
        code, summary = self.batch(lambda *a: (None, result()), limit_mb=-1)
        self.assertEqual((2, "incomplete", "disk-limit"), (code, summary["status"], summary["lastRun"]["endedBy"]))

    def test_checks_that_never_ran_make_a_long_run_incomplete(self):
        code, summary = self.batch(lambda *a: (None, result()), cases=100)
        self.assertEqual((2, "incomplete"), (code, summary["status"]))
        self.assertIn("mail.present", summary["lastRun"]["gaps"])

    def test_the_next_run_goes_on_with_new_seeds(self):
        self.batch(lambda *a: (None, result()))
        self.assertEqual([4, 6], self.batch(lambda *a: (None, result()))[1]["lastRun"]["seeds"])

    def test_a_later_build_says_which_findings_are_gone(self):
        self.batch(lambda *a: (None, result(finding())))
        mark = next(iter(json.loads((self.state / "state.json").read_text("utf-8"))["findings"]))
        (self.state / "findings" / mark).mkdir(parents=True)
        (self.state / "findings" / mark / "case.json").write_text("{}", "utf-8")
        code, summary = self.batch(lambda *a: (None, result()), revision="r2")
        self.assertEqual((0, "clean", "r2"), (code, summary["status"], summary["findings"][mark]["fixedAt"]))

    def test_the_folder_size_survives_files_that_go_away(self):
        folder, stop = self.state / "busy", threading.Event()
        folder.mkdir(parents=True)

        def churn():
            while not stop.is_set():
                for i in range(20):
                    (folder / str(i)).write_bytes(b"x")
                for i in range(20):
                    (folder / str(i)).unlink()
        other = threading.Thread(target=churn)
        other.start()
        try:
            for _ in range(300):
                fuzz.folder_size(self.state)
        finally:
            stop.set()
            other.join()


class Generator(unittest.TestCase):
    def test_the_same_seed_gives_the_same_case(self):
        for family in gen.FAMILIES:
            self.assertEqual(gen.make(7, family), gen.make(7, family))

    def test_only_reserved_addresses(self):
        for seed in range(30):
            for account in gen.make(seed, "mail")["accounts"]:
                for folder in account["folders"]:
                    for mail in folder["mails"]:
                        for _, address in [*mail["from"], *mail.get("to", [])]:
                            self.assertRegex(address, r"@([a-z]+\.)?example\.(com|org|net)$")

    def test_big5_has_the_bytes_that_browsers_read(self):
        self.assertEqual("c6f9", "こ".encode(mailgen.codec("big5")).hex())     # WHATWG Encoding, index-big5

    def test_a_draft_was_never_sent(self):
        draft = {"id": "m1x", "from": [["A", "a@example.com"]], "date": {"s": 1767604500, "z": 0, "f": "no-seconds"}, "extra": [["X-Mozilla-Draft-Info", "x"]], "body": {"k": "text", "sub": "plain", "text": ["a"]}}
        self.assertIsNone(mailgen.facts(draft)["sent"])

    def test_a_time_that_does_not_exist_has_the_offset_before_the_gap(self):
        rules = [(2, 2006, -60, 0, -60, (0, 10, 0, 5, 3, 0, 0, 0), (0, 3, 0, 5, 2, 0, 0, 0))]
        at = datetime.datetime(2023, 3, 26, 2, 0)
        self.assertEqual(recur.to_utc(at, "Europe/Copenhagen", fold=0), recur.zone_utc(rules, at))        # Outlook, not Thunderbird


    def test_the_end_and_the_reminder_of_an_event_over_a_clock_change(self):
        """Seen in Thunderbird 162.0 and ESR 153.9, and in Outlook 16."""
        def facts(start, end, **more):
            return pimgen.event_facts({"id": "e1x", "title": "e1x", "created": 0, "modified": 0, "tz": "America/New_York", "start": start, "end": end, **more})

        def ends(rule, start, end):
            return [d[1] for d in facts(start, end, rule=rule)["dates"]]

        def utc(*parts):
            return pimgen.ft(datetime.datetime(*parts))
        self.assertEqual([utc(2026, 11, 1, 8, 7), utc(2026, 12, 2, 8, 7)], ends({"freq": "MONTHLY", "count": 2}, "20261003T000000", "20261101T020700"))
        self.assertEqual([utc(2022, 3, 13, 9, 15), utc(2022, 3, 14, 9, 15)], ends({"freq": "DAILY", "count": 2}, "20220301T000000", "20220313T061500"))
        self.assertEqual([utc(2022, 3, 13, 10, 15)], ends(None, "20220301T000000", "20220313T061500"))
        week = [{"s": -7 * 86400}]
        self.assertEqual(10020, facts("20270316T090000", "20270316T100000", alarms=week)["reminder"])
        self.assertEqual(10140, facts("20261103T090000", "20261103T100000", alarms=week)["reminder"])
        self.assertEqual(10080, facts("20260803T090000", "20260803T100000", alarms=week)["reminder"])
        self.assertEqual(10080, facts("20270316T090000", "20270316T100000", alarms=week, rule={"freq": "DAILY", "count": 2})["reminder"])
        self.assertEqual(10020, facts("20270316T090000", "20270316T100000", alarms=week, rule={"freq": "DAILY", "count": 1})["reminder"])   # one date is no series
        self.assertTrue(facts("20270316T090000", "20270316T100000", alarms=week * 2, rule={"freq": "DAILY"})["longReminder"])

    def test_an_abandoned_calendar_does_not_harm_the_next_one(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "x" / "local.sqlite"
            old = pimgen.Store(path)
            try:
                shutil.rmtree(path.parent)
            except PermissionError:
                old.db.close()
                self.skipTest("Windows does not delete an open file")
            new = pimgen.Store(path)
            old.db.close()
            new.db.execute("CREATE TABLE more (a)")
            new.close()

    def test_a_task_without_an_end_has_its_dates_to_the_same_last_day_in_every_zone(self):
        last = pimgen.day_of(pimgen.HORIZON)
        for zone, hour in (("Asia/Tokyo", "023000"), ("America/Los_Angeles", "203000"), ("Europe/Copenhagen", "120000")):
            task = {"id": "t1x", "title": "t1x", "created": 1581729416, "modified": 1604015291, "due": "20341220T" + hour, "tz": zone, "rule": {"freq": "DAILY"}}
            with self.subTest(zone):
                dates = [int(due) for _, due, _ in pimgen.task_facts(task)["dates"]]
                self.assertEqual((int(last), len(range(dates[0], int(last) + 1, 864000000000))), (dates[-1], len(dates)))

    def test_a_ticked_date_that_the_rule_does_not_have_is_a_finished_date(self):
        # 6 August 2020 is a Thursday, 18 August a Tuesday: as in a case whose rule lost its days when it was made smaller.
        task = {"id": "t1", "title": "t", "created": 1581729416, "modified": 1604015291, "due": "20200806T020000", "tz": "Asia/Kolkata", "rule": {"freq": "WEEKLY", "count": 4}, "ticked": ["20200813T020000", "20200818T020000"]}
        dates = pimgen.task_facts(task)["dates"]
        self.assertEqual(5, len(dates))
        self.assertEqual([pimgen.day_of(datetime.datetime(2020, 8, 12)), pimgen.day_of(datetime.datetime(2020, 8, 17))], sorted(due for _, due, done in dates if done))


class ContactAddresses(unittest.TestCase):
    def test_the_order_is_that_of_thunderbird(self):
        for kinds, order in ((["", ""], "ab"), (["", "PREF=1"], "ba"), (["PREF=1", "PREF=1"], "ab"), (["PREF=3", "PREF=2;TYPE=WORK", ""], "bac"), (["TYPE=HOME", "TYPE=WORK", ""], "abc"), (None, "ab")):
            card = {"id": "c1x", "mails": list("abc")[:len(kinds or "ab")], **({"mailKinds": kinds} if kinds else {})}
            with self.subTest(kinds):
                self.assertEqual(list(order), pimgen.mail_order(card))
        self.assertIn("EMAIL;PREF=1:a\r\nEMAIL:b", pimgen.vcard({"id": "c1x", "mails": ["a", "b"]}))
        self.assertIn("EMAIL;TYPE=HOME:a", pimgen.vcard({"id": "c1x", "mails": ["a"], "mailKinds": ["TYPE=HOME"]}))


class TaskReminder(unittest.TestCase):
    def test_a_moved_reminder_is_only_expected_when_the_clock_here_moves_against_the_task(self):
        def moved(zone, shift, **more):
            task = {"id": "t1x", "title": "t1x", "created": 0, "modified": 0, "due": "20270301T120000", "tz": zone, "rule": {"freq": "DAILY"}, "alarms": [{"s": -900}], **more}
            with mock.patch.object(pimgen, "here", lambda utc: utc + datetime.timedelta(hours=shift(utc))):
                return pimgen.task_facts(task)["movedReminder"]
        summer = lambda utc: 2 if 4 <= utc.month <= 9 else 1
        self.assertTrue(moved("Asia/Tokyo", summer))
        self.assertFalse(moved("Asia/Tokyo", lambda utc: 1))
        self.assertFalse(moved("Asia/Tokyo", summer, alarms=[]))
        self.assertFalse(moved("Asia/Tokyo", summer, rule={"freq": "DAILY", "count": 5}))


class TaskPattern(unittest.TestCase):
    """A weekly task on Mondays from 1 March 2027 to 29 March, as Outlook 16 went through it."""

    @staticmethod
    def dates(deleted, moved):
        def minutes(month, day, hour=0):
            return int((datetime.datetime(2027, month, day, hour) - datetime.datetime(1601, 1, 1)).total_seconds() // 60)
        blob = struct.pack("<HHHHHIIII", 0x3004, 0x3004, 0x200B, 1, 0, 6 * 1440, 1, 0, 2) + struct.pack("<III", 0x2021, 5, 0)
        blob += struct.pack("<I", len(deleted)) + b"".join(struct.pack("<I", minutes(*d)) for d in deleted)
        blob += struct.pack("<I", len(moved)) + b"".join(struct.pack("<I", minutes(*d)) for d in moved)
        blob += struct.pack("<II", minutes(3, 1), minutes(3, 29))
        first = pimgen.ft(datetime.datetime(2027, 3, 1))
        shown = judge.Judge.task_dates({judge.TASK + "0x8104": first, judge.TASK + "0x8105": first, judge.TASK + "0x8116": {"base64": base64.b64encode(blob).decode()}})
        return [(int(d[0]) - int(first)) // 864000000000 + 1 if d[1] else d[0] for d in shown]

    def test_a_deleted_date_is_passed_over_and_a_moved_one_is_on_its_new_day(self):
        self.assertEqual([1, 8, 15, 22, 29], self.dates([], []))
        self.assertEqual([1, 8, 29], self.dates([(3, 15), (3, 22)], []))
        self.assertEqual([1, 7, 15, 22, 29], self.dates([(3, 8)], [(3, 7)]))
        self.assertEqual([1, 7, 21, 29], self.dates([(3, 8), (3, 15), (3, 22)], [(3, 7), (3, 21)]))

    def test_a_date_that_is_moved_onto_another_one_is_lost(self):
        self.assertEqual([1, 8, 22, 29], self.dates([(3, 15)], [(3, 8)]))

    def test_a_moved_date_with_a_time_is_never_right(self):
        self.assertEqual(["a moved date with a time"], self.dates([(3, 8)], [(3, 8, 1)]))


class DeletedMail(unittest.TestCase):
    def test_only_a_deleted_mail_that_holds_no_other_may_be_missing(self):
        def mail(n, mark): return b"X-Mozilla-Status: " + mark + b"\r\nSubject: %d\r\n\r\nText %d\r\n\r\n" % (n, n)
        start = b"From - Mon Jan 05 10:15:00 2026\r\n"
        self.assertEqual(start + mail(2, b"0001"), pipeline.Case.without_deleted(start + mail(1, b"0009") + start + mail(2, b"0001")))
        self.assertEqual(b"", pipeline.Case.without_deleted(start + mail(1, b"0009") + mail(2, b"0008")))
        both = start + mail(1, b"0009") + mail(2, b"0001")
        self.assertEqual(both, pipeline.Case.without_deleted(both))


class PicturesBetweenTexts(unittest.TestCase):
    """Finding e0c12af5467b: two of them side by side are one line, and only a line with one was understood."""

    def compare(self, shown):
        picture = {"k": "file", "name": "a.jpg", "type": "image/jpeg", "data": {"seed": 1, "size": 3}, "disp": "inline"}
        page, text = {"k": "text", "sub": "html", "text": ["one"], "cs": "utf-8"}, {"k": "text", "sub": "plain", "text": ["two"], "cs": "utf-8"}
        related = {"k": "multi", "sub": "related", "parts": [page, {**picture, "cid": "x@example.com"}]}
        attached = {**picture, "disp": "attachment"}
        facts = mailgen.body_facts({"k": "multi", "sub": "mixed", "parts": [related, picture, attached, picture, text, picture]})
        return judge.shown_lines(facts, shown, ["x@example.com", "image2@generated.continumail", None, "image4@generated.continumail", None])

    def test_the_right_pictures_at_their_place_are_right(self):
        for shown in ("one\n[cid:image2@generated.continumail][cid:image4@generated.continumail]two",
                      "one\n[cid:image2@generated.continumail]\n[cid:image4@generated.continumail]\ntwo", "one\ntwo"):
            wanted, actual = self.compare(shown)
            self.assertEqual(wanted, actual)

    def test_anything_else_is_a_finding(self):
        for shown in ("one\n[cid:image4@generated.continumail][cid:image2@generated.continumail]two", "[cid:image2@generated.continumail]one\ntwo",
                      "one\n[cid:image2@generated.continumail][cid:image2@generated.continumail]two", "one\n[cid:image3@generated.continumail]two",
                      "one\ntwo[cid:image2@generated.continumail]", "one[cid:image2@generated.continumail]"):
            wanted, actual = self.compare(shown)
            self.assertNotEqual(wanted, actual, shown)


class Shrinker(unittest.TestCase):
    def test_it_keeps_only_what_the_finding_needs(self):
        case = gen.make(3, "mail")
        token = case["accounts"][0]["folders"][0]["mails"][0]["id"]
        small, _ = shrink.smaller(case, lambda c: token in json.dumps(c["accounts"]), minutes=0.2, runs=2000, item=token)
        self.assertIn(token, json.dumps(small["accounts"]))
        self.assertEqual(1, sum(len(f["mails"]) for a in small["accounts"] for f in a["folders"]))
        self.assertLess(len(json.dumps(small)), len(json.dumps(case)) / 5)


if __name__ == "__main__":
    unittest.main()
