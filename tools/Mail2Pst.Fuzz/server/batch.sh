#!/bin/bash
# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
# One batch, started by continumail-harness.service: whole profiles first, then the targets of libFuzzer.
# Exit: 0 nothing new, 1 new findings, 2 one of the two proves nothing. The other one runs all the same.
here=$(readlink -f /opt/continumail-harness/current)      # read once, so a deployment does not mix two builds
state=/var/lib/continumail-harness/state
mkdir -p "$state/templates" /tmp/h
python3 "$here/source/tools/fuzz/more.py" run --cli "$here/cli/Mail2Pst.Cli" --validator "$here/pst-validate" --state "$state/templates" \
    --revision "$(cat "$here/revision")" --minutes 20 --jobs 1 --limit-mb 800 --reserve-gb 8
first=$?
python3 "$here/runner.py" run --build "$here" --state "$state" --tmp /tmp/h --minutes 35
second=$?
exit $(( first > second ? first : second ))
