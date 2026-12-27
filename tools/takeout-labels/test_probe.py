# SPDX-License-Identifier: GPL-3.0-or-later
import io
import unittest
from probe import compare


def sample(values):
    return io.BytesIO("".join(
        f"From sender Sat Jan 01 00:00:00 2022\r\nSubject: CM-Test-{key}\r\n"
        f"X-Gmail-Labels: {value},Common\r\n\r\nX-Gmail-Labels: Ignore\r\n"
        for key, value in zip("DCBA", values)).encode())


class ProbeTests(unittest.TestCase):
    def test_folded_encoded_and_quoted(self):
        stream = sample(['Archive,New,Star', 'Archive,Seen',
                         '"In,box",New', '"In,box",Seen,\r\n =?UTF-8?Q?Star?='])
        self.assertEqual(compare(stream), dict(inbox="In,box", archived="Archive",
                                                opened="Seen", unread="New", starred="Star"))

    def test_ambiguous_and_absent(self):
        result = compare(sample(["New,Other", "Seen", "New,Other", "Seen"]))
        self.assertIsNone(result["unread"])
        self.assertIsNone(result["archived"])

    def test_missing_control(self):
        with self.assertRaises(ValueError):
            compare(sample(["New"]))
