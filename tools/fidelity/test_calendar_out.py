# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests of calendar_out.py: its own reader of calendar files, its rules and its time zones."""

import datetime
import unittest
from unittest import mock

import calendar_out as c

HEAD = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n"
BERLIN = ("BEGIN:VTIMEZONE\r\nTZID:Europe/Berlin\r\nBEGIN:STANDARD\r\nDTSTART:16010101T030000\r\nTZOFFSETFROM:+0200\r\nTZOFFSETTO:+0100\r\nRRULE:FREQ=YEARLY;BYDAY=-1SU;BYMONTH=10\r\nEND:STANDARD\r\n"
          "BEGIN:DAYLIGHT\r\nDTSTART:16010101T020000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nRRULE:FREQ=YEARLY;BYDAY=-1SU;BYMONTH=3\r\nEND:DAYLIGHT\r\nEND:VTIMEZONE\r\n")


def file(lines, zones="", kind="VEVENT"):
    return c.File((HEAD + zones + f"BEGIN:{kind}\r\nUID:a\r\nDTSTAMP:20260101T000000Z\r\n" + lines + f"END:{kind}\r\nEND:VCALENDAR\r\n").encode())


def days(rule, start, until="20301231"):
    return [f"{d:%Y%m%d}" for d in c.expand(rule, c.moment(start), c.moment(until), lambda t: t)]


class Rules(unittest.TestCase):
    def test_dates_that_other_programs_agree_on(self):
        # Examples of RFC 5545, 3.8.5.3.
        self.assertEqual(["19970902", "19970904", "19970909", "19970911"], days("FREQ=WEEKLY;COUNT=4;WKST=SU;BYDAY=TU,TH", "19970902"))
        self.assertEqual(["19970805", "19970810", "19970819", "19970824"], days("FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=TU,SU;WKST=MO", "19970805"))
        self.assertEqual(["19970805", "19970817", "19970819", "19970831"], days("FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=TU,SU;WKST=SU", "19970805"))
        self.assertEqual(["19970929", "19971030", "19971127", "19971230"], days("FREQ=MONTHLY;COUNT=4;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-2", "19970929"))
        self.assertEqual(["20240229", "20280229"], days("FREQ=YEARLY", "20240229"))
        self.assertEqual(["20260131", "20260331", "20260531"], days("FREQ=MONTHLY;COUNT=3", "20260131"))
        self.assertEqual(["20260131", "20260228", "20260331"], days("FREQ=MONTHLY;COUNT=3;BYMONTHDAY=-1", "20260131"))

    def test_until_counts_itself(self):
        self.assertEqual(["20260101", "20260102"], days("FREQ=DAILY;UNTIL=20260102", "20260101"))


class MovedDates(unittest.TestCase):
    def test_a_moved_date_counts_as_far_as_the_rule_is_looked_at(self):
        task = "SUMMARY:t\r\nDUE;VALUE=DATE:20340103\r\nRRULE:FREQ=WEEKLY;INTERVAL=4;UNTIL=20461211\r\nEXDATE;VALUE=DATE:20340131,20350130\r\nRDATE;VALUE=DATE:20340130,20350129\r\n"
        dates = [d[0] for d in file(task, "", "VTODO").dates("a")]
        self.assertIn(datetime.datetime(2034, 1, 30), dates)
        self.assertEqual(13, len(dates))
        self.assertLess(dates[-1], datetime.datetime(2035, 1, 1))

    def test_dates_without_a_rule_all_count(self):
        self.assertEqual(3, len(file("SUMMARY:t\r\nDUE;VALUE=DATE:20340103\r\nRDATE;VALUE=DATE:20340131,20450101\r\n", "", "VTODO").dates("a")))


INDIA = "BEGIN:VTIMEZONE\r\nTZID:Asia/Kolkata\r\nBEGIN:STANDARD\r\nDTSTART:16010101T000000\r\nTZOFFSETFROM:+0530\r\nTZOFFSETTO:+0530\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n"


class DaysThatMove(unittest.TestCase):
    """03:30 in India is midnight in Berlin in summer, and 23:00 of the day before in winter. Outlook only adds one day for each date."""

    def differences(self, rule="FREQ=DAILY", unchecked=True, change=lambda n, day: day, title="t"):
        lines = f"SUMMARY:t\r\nDTSTART;TZID=Asia/Kolkata:20331025T033000\r\nRRULE:{rule}\r\n"
        item = file(lines, INDIA, "VTODO")
        step = datetime.timedelta(days=int(dict(part.split("=") for part in rule.split(";")).get("INTERVAL", 1)))
        first = datetime.datetime(2033, 10, 25)
        says = {"title": title, "class": 0, "importance": 1, "text": "", "state": 0, "done": 0, "at": None, "reminder at": None, "bare": False, "both": (True, False)}
        wanted = [(change(n, first + n * step), change(n, first + n * step), True, says) for n in range(len(item.dates("a")))]
        asked = []
        here = lambda t: c.recur.to_utc(t, "UTC") + datetime.timedelta(hours=2 if datetime.datetime(2033, 3, 27, 1) <= t < datetime.datetime(2033, 10, 30, 1) or t >= datetime.datetime(2034, 3, 26, 1) and t < datetime.datetime(2034, 10, 29, 1) else 1)
        message = {"node": 1, "class": "IPM.Task", "attachments": [], "props": {c.MARK: "uid=a\n"}}
        with mock.patch.object(c, "pst_dates", lambda m: wanted), mock.patch.object(c, "account", lambda *a: []), mock.patch.object(c.pim.pimgen, "here", here):
            wrong = c.judge_pst([message], item, lambda uid: asked.append(uid) or unchecked)
        return [w for w in wrong if "day" in w[1] or "title" in w[1]], asked

    def test_only_what_the_import_reports_is_excused(self):
        self.assertEqual(([], ["a"]), self.differences())
        self.assertGreater(len(self.differences(unchecked=False)[0]), 100)

    def test_every_other_day_is_found(self):
        day = datetime.timedelta(days=1)
        for by in (-2, -1, 1, 2):
            self.assertGreater(len(self.differences(change=lambda n, d: d + by * day)[0]), 100, by)
            self.assertNotEqual([], self.differences(change=lambda n, d: d + by * day if n == 40 else d)[0], by)

    def test_another_value_of_such_a_date_is_found(self):
        self.assertGreater(len(self.differences(title="u")[0]), 100)

    def test_another_rule_is_not_excused(self):
        wrong, asked = self.differences("FREQ=DAILY;INTERVAL=2")
        self.assertGreater(len(wrong), 50)
        self.assertEqual([], asked)


class Files(unittest.TestCase):
    def test_a_series_keeps_its_time_on_the_clock(self):
        dates = file("DTSTART;TZID=Europe/Berlin:20260326T090000\r\nDTEND;TZID=Europe/Berlin:20260326T100000\r\nRRULE:FREQ=WEEKLY;COUNT=2\r\n", BERLIN).dates("a")
        self.assertEqual([datetime.datetime(2026, 3, 26, 8), datetime.datetime(2026, 4, 2, 7)], [d[0] for d in dates])

    def test_the_clock_changes_within_the_first_date(self):
        # As seen in Thunderbird 162: both end at 15:00, and at 16:00 when no zone is given.
        for zone, first, later in ((";TZID=Europe/Berlin", 13, 13), ("", 14, 14)):
            dates = file(f"DTSTART{zone}:20270327T130000\r\nDTEND{zone}:20270328T160000\r\nRRULE:FREQ=WEEKLY;COUNT=2\r\n", BERLIN).dates("a")
            self.assertEqual([datetime.datetime(2027, 3, 28, first), datetime.datetime(2027, 4, 4, later)], [d[1] for d in dates])

    def test_wrong_rules_of_a_known_zone_are_found(self):
        with self.assertRaisesRegex(ValueError, "rules of Europe/Berlin"):
            file("DTSTART;TZID=Europe/Berlin:20260315T090000\r\n", BERLIN.replace("BYDAY=-1SU;BYMONTH=3", "BYDAY=2SU;BYMONTH=3")).dates("a")

    def test_what_is_not_in_the_series_is_found(self):
        series = "DTSTART:20260310T090000Z\r\nDTEND:20260310T100000Z\r\nRRULE:FREQ=DAILY;COUNT=3\r\n"
        self.assertEqual(2, len(file(series + "EXDATE:20260311T090000Z\r\n").dates("a")))
        for line in ("EXDATE:20260311T100000Z\r\n", "EXDATE;VALUE=DATE:20260311\r\n"):
            with self.assertRaises(ValueError):
                file(series + line).dates("a")
        with self.assertRaises(ValueError):
            file(series.replace("COUNT=3", "COUNT=3;BYDAY=WE")).dates("a")          # the first date is none of its rule

    def test_a_series_that_begins_after_the_horizon_is_looked_at_too(self):
        series = "DTSTART:20360402T090000Z\r\nDTEND:20360402T100000Z\r\nRRULE:FREQ=DAILY;UNTIL=20360405T090000Z\r\n"
        self.assertEqual(4, len(file(series).dates("a")))
        with self.assertRaises(ValueError):
            file(series + "EXDATE:20360407T090000Z\r\n").dates("a")

    def test_a_changed_date_after_the_horizon_does_not_count(self):
        series = "DTSTART:20260310T090000Z\r\nDTEND:20260310T100000Z\r\nRRULE:FREQ=YEARLY\r\n"
        with_date = lambda at: file(series + f"END:VEVENT\r\nBEGIN:VEVENT\r\nUID:a\r\nDTSTAMP:20260101T000000Z\r\nRECURRENCE-ID:{at}T090000Z\r\nDTSTART:{at}T110000Z\r\nDTEND:{at}T120000Z\r\n").dates("a")
        self.assertEqual(9, len(with_date("20300310")))        # 2026 to 2034
        self.assertEqual(9, len(with_date("20400310")))
        with self.assertRaisesRegex(ValueError, "no date of the series"):
            with_date("20300311")

    def test_the_form_of_the_text_is_checked(self):
        good = "DTSTART:20260310T090000Z\r\n"
        file(good)
        for bad in (good + good, good + "SUMMARY:" + "x" * 80 + "\r\n", good + "SUMMARY:a\x00b\r\n", good + "SUMMARY:a\nb\r\n", good + "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:PT0S\r\nEND:VALARM\r\n"):
            with self.assertRaises(ValueError):
                file(bad)
        with self.assertRaises(KeyError):
            file("DTSTART;TZID=Nowhere:20260310T090000\r\n").dates("a")

    def test_every_line_is_compared_with_the_source(self):
        event = file("DTSTART:20260310T090000Z\r\nSUMMARY:One\\, two\r\n")
        lines = sorted([("DTSTART", (), "20260310T090000Z"), ("SUMMARY", (), "One, two")])
        self.assertEqual([], c.judge_source({("a", None): (lines, [])}, event))
        self.assertEqual(2, len(c.judge_source({("a", None): ([lines[0], ("SUMMARY", (), "One")], [])}, event)))
        self.assertEqual(2, len(c.judge_source({("b", None): (lines, [])}, event)))


class NearAChangeOfTheClock(unittest.TestCase):
    """29 March and 25 October 2026 in Berlin. Measured: 03:00 to 03:30 and 02:00 to 02:30 are an hour wrong after a restart."""

    def look(self, lines):
        with mock.patch.object(c, "Here", file("DTSTART:20260101T000000Z\r\n", BERLIN).zones["Europe/Berlin"]):
            return file(lines, BERLIN)

    def test_a_line_with_a_zone_in_a_wrong_hour_is_found(self):
        for clock, wrong in (("20260329T013000", 0), ("20260329T030000", 1), ("20260329T033000", 1), ("20260329T040000", 0), ("20261025T013000", 0), ("20261025T020000", 1), ("20261025T023000", 1), ("20261025T030000", 0)):
            for name in ("DTSTART", "DTEND", "RECURRENCE-ID"):
                other = "" if name == "DTSTART" else "DTSTART:20260601T100000Z\r\n"
                self.assertEqual(wrong, len(self.look(f"{other}{name};TZID=Europe/Berlin:{clock}\r\n").unsafe), (name, clock))

    def test_the_first_of_two_hours_in_america_needs_its_hidden_line(self):
        zone = BERLIN.replace("Europe/Berlin", "America/New_York").replace("+0200", "-0400").replace("+0100", "-0500").replace("BYDAY=-1SU;BYMONTH=10", "BYDAY=1SU;BYMONTH=11").replace("BYDAY=-1SU;BYMONTH=3", "BYDAY=2SU;BYMONTH=3").replace("T030000", "T020000")
        line = "DTSTART;TZID=America/New_York:20261101T013000\r\n"
        mark = lambda exact: f"X-CONTINUMAIL-TIME:S=20261101T063000Z/{exact}/America%2FNew_York\r\n"
        with mock.patch.object(c, "Here", file("DTSTART:20260101T000000Z\r\n", zone).zones["America/New_York"]):
            self.assertEqual([1, 0, 1], [len(file(line + more, zone).unsafe) for more in ("", mark("20261101T053000Z"), mark("20261101T043000Z"))])

    def test_utc_is_wrong_in_the_views_only(self):
        self.assertEqual(1, len(self.look("DTSTART:20260329T010000Z\r\n").unsafe))
        self.assertEqual(0, len(self.look("DTSTART:20260601T100000Z\r\nRECURRENCE-ID:20260329T010000Z\r\n").unsafe))

    def test_the_exact_line_comes_back(self):
        mark = "X-CONTINUMAIL-TIME:S=20260329T030000/20260329T010000Z/Europe%2FBerlin\r\n"
        good = self.look("DTSTART:20260329T030000\r\n" + mark)
        self.assertEqual(([], ("DTSTART", {"TZID": "Europe/Berlin"}, "20260329T030000")), (good.unsafe, good.items[0].one("DTSTART")))
        # A clock that is not the one of the exact time, and a hidden line of another time.
        self.assertEqual(1, len(self.look("DTSTART:20260329T040000\r\n" + mark.replace("S=20260329T03", "S=20260329T04")).unsafe))
        with self.assertRaisesRegex(ValueError, "another DTSTART"):
            self.look("DTSTART:20260329T040000\r\n" + mark)


class Kept(unittest.TestCase):
    def test_a_kept_value_must_have_every_byte(self):
        part = file("DTSTART:20260310T090000Z\r\nX-CONTINUMAIL-VALUE:0006200200000000c000000000000046/8205/0003/BAAAAA==\r\n").items[0]
        key = c.APPOINTMENT(0x8205)
        self.assertTrue(c.has_kept(c.kept_lines(part), key, 4))
        self.assertFalse(c.has_kept(c.kept_lines(part), key, 3))
        self.assertFalse(c.has_kept(c.kept_lines(part), c.APPOINTMENT(0x8206), 4))


if __name__ == "__main__":
    unittest.main()
