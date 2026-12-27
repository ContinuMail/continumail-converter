# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""The two programs that the tests start. The reader has two names, because CI and the tests in C# grew up with different ones."""
import os
import unittest

NEEDED = "MAIL2PST_CLI and MAIL2PST_VALIDATOR (or MAIL2PST_PST_VALIDATOR) must name the two programs"


def named():
    """(converter, reader), each None when it is not set."""
    get = os.environ.get
    return get("MAIL2PST_CLI") or None, get("MAIL2PST_VALIDATOR") or get("MAIL2PST_PST_VALIDATOR") or None


def both():
    """Both, or the test is skipped. With MAIL2PST_FIDELITY_REQUIRED=1 it fails instead."""
    if all(named()):
        return named()
    if os.environ.get("MAIL2PST_FIDELITY_REQUIRED") == "1":
        raise AssertionError(NEEDED)
    raise unittest.SkipTest(NEEDED)
