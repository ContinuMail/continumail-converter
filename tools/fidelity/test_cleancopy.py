# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""The copy of a PST to give away, judged without the converter's own code."""
import json
import os
import subprocess
import tempfile
import unittest

import programs
import pstspace

CLI, VALIDATOR = programs.named()
PRIVATE = {"0x6610", "0x6611", "0x6612", "0x6613", "0x6614"}

MAIL = b"""From - Mon Jan 01 00:00:00 2024
X-Mozilla-Status: 0001
From: a@example.com
To: b@example.org
Subject: number %d
X-Odd:kept
Message-ID: <%d@example.com>
Content-Type: multipart/mixed; boundary=m

--m
Content-Type: text/html

<p>text</p>
--m
Content-Type: message/rfc822

From: c@example.net
Subject: inner
X-Odd:inside

inner text
--m
Content-Type: application/octet-stream; name=f.bin
Content-Disposition: attachment; filename=f.bin
Content-Transfer-Encoding: base64

%s
--m--

"""


# The size of a mail and of its files. ScanPST compares these with the content, and the copy must have smaller ones.
SIZES = {"0x0E08", "0x6604"}


def without(message, removed):
    props = {k: v for k, v in message["props"].items() if k not in PRIVATE | SIZES}
    removed += [k for k in message["props"] if k in PRIVATE]
    files = [{**a, "message": without(a["message"], removed), "props": {k: v for k, v in a["props"].items() if k not in ("0x0E20", "0x3701")}}
             if a.get("message") else a for a in message.get("attachments") or []]
    return {**message, "props": props, "attachments": files}


def dump(path):
    return json.loads(subprocess.run([VALIDATOR, "--dump", path], capture_output=True, check=True).stdout)


def judge(before, after):
    """What is wrong with the copy, as text. Also used on a PST that Outlook has edited."""
    wrong, one, two = [], dump(before), dump(after)
    if two["errors"]:
        wrong.append("the reader reports errors")
    left = []
    now = [without(m, left) for m in two["messages"]]
    if left:
        wrong.append(f"{len(left)} private values are left")
    if now != [without(m, []) for m in one["messages"]]:
        wrong.append("the messages differ")
    if {k: v for k, v in one.items() if k != "messages"} != {k: v for k, v in two.items() if k != "messages"}:
        wrong.append("something beside the messages differs")
    data = open(after, "rb").read()
    if pstspace.leftovers(data):
        wrong.append("there is content that nothing points to")
    if pstspace.unreachable(data):
        wrong.append("there are blocks without a node")
    if pstspace.miscounted(data):
        wrong.append("the counts of the blocks are wrong")
    return wrong


@unittest.skipUnless(CLI and VALIDATOR, "needs the converter and the reader")
class CleanCopyTest(unittest.TestCase):
    def test_copy(self):
        with tempfile.TemporaryDirectory() as work:
            with open(work + "/box", "wb") as box:
                for i in range(450):  # more than one batch
                    box.write(MAIL % (i, i, b"QUJD" * (18 + i % 7 * 700)))
            with open(work + "/cfg.json", "w") as config:
                json.dump({"outputs": [{"name": "Out", "sources": [{"path": work + "/box", "type": "mbox"}]}]}, config)
            subprocess.run([CLI, "convert", "--config", work + "/cfg.json", "--output", work + "/out"], check=True, capture_output=True)
            run = subprocess.run([CLI, "clean-copy", "--input", work + "/out/Out.pst", "--output", work + "/copy.pst"], check=True, capture_output=True, stdin=subprocess.DEVNULL)
            self.assertEqual(json.loads(run.stdout.splitlines()[-1])["mailsCleaned"], 900)
            self.assertEqual(judge(work + "/out/Out.pst", work + "/copy.pst"), [])
            self.assertIn("1350 private values are left", judge(work + "/out/Out.pst", work + "/out/Out.pst"))


if __name__ == "__main__":
    unittest.main()
