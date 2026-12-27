# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Checks the signatures of the corpus with OpenSSL and GnuPG and the public keys, without the converter's own code.

The program has no keys. It may call a signature verified only for S/MIME, and it may never call one broken that is good.
"""

import base64
import hashlib
import os
import re
import shutil
import subprocess
import tempfile
from email import message_from_bytes
from pathlib import Path

KEYS = Path(__file__).resolve().parent / "keys"


def _tool(name):
    git = Path(shutil.which("git") or "").parent.parent
    for place in (None, str(git / "usr" / "bin"), str(git / "mingw64" / "bin")):
        if found := shutil.which(name, path=place):
            return found
    raise FileNotFoundError(f"{name} is needed to check signatures")


def _run(name, *arguments, data=None, env=None):
    return subprocess.run([_tool(name), *map(str, arguments)], input=data, capture_output=True, env=env, timeout=60)


def _crlf(data):
    return re.sub(rb"\r?\n", b"\r\n", data)


def _parts(mail, boundary):
    """The raw parts between the lines of a boundary."""
    line = rb"(?:\A|\r\n)--" + re.escape(boundary.encode()) + rb"(?:--)?[ \t]*(?:\r\n|\Z)"
    return re.split(line, mail)[1:-1]


def _smime(mail, part, folder):
    if part.get_content_type() == "multipart/signed":
        content, signature = _parts(mail, part.get_boundary())
        (folder / "content").write_bytes(content)
        data = part.get_payload(1).get_payload(decode=True)
        extra = ["-content", folder / "content"]
    else:
        data, extra = part.get_payload(decode=True), []
    return _run("openssl", "cms", "-verify", "-binary", "-inform", "DER", "-CAfile", KEYS / "smime-public.crt", "-purpose", "any",
                "-no_check_time", *extra, data=data).returncode == 0


def _pgp(mail, part, folder):
    content, _ = _parts(mail, part.get_boundary())
    (folder / "content").write_bytes(content)
    (folder / "signature").write_bytes(part.get_payload(1).get_payload(decode=True))
    home = folder / "gpg"
    home.mkdir(mode=0o700)
    where = _run("cygpath", "-u", home).stdout.decode().strip() if os.name == "nt" else str(home)
    env = dict(os.environ, GNUPGHOME=where)
    try:
        _run("gpg", "--batch", "--quiet", "--import", (KEYS / "pgp-public.asc").as_posix(), env=env)
        return _run("gpg", "--batch", "--trust-model", "always", "--verify", (folder / "signature").as_posix(), (folder / "content").as_posix(), env=env).returncode == 0
    finally:
        _run("gpgconf", "--kill", "all", env=env)


def _dkim(mail, folder):
    """RFC 6376 with relaxed header fields and a simple body, as the corpus has it."""
    head, _, body = mail.partition(b"\r\n\r\n")
    fields = [field.partition(b":") for field in re.split(rb"\r\n(?![ \t])", head)]
    signature = next(value for name, _, value in fields if name.lower() == b"dkim-signature")
    tags = dict(re.sub(rb"\s", b"", tag).split(b"=", 1) for tag in signature.split(b";"))
    if tags[b"c"] != b"relaxed/simple" or tags[b"a"] != b"rsa-sha256":
        raise ValueError("another DKIM method")
    body = re.sub(rb"(\r\n)*\Z", b"\r\n", body, count=1)
    if base64.b64encode(hashlib.sha256(body).digest()) != tags[b"bh"]:
        return False

    def relaxed(value):
        return re.sub(rb"[ \t]+", b" ", value.replace(b"\r\n", b"")).strip()
    left, covered = [(name.strip().lower(), value) for name, _, value in fields], b""
    for name in tags[b"h"].split(b":"):
        at = next((i for i in reversed(range(len(left))) if left[i][0] == name.lower()), None)
        if at is not None:
            covered += name.lower() + b":" + relaxed(left.pop(at)[1]) + b"\r\n"
    covered += b"dkim-signature:" + re.sub(rb"b=[^;]*\Z", b"b=", relaxed(signature))
    (folder / "signature").write_bytes(base64.b64decode(tags[b"b"]))
    return _run("openssl", "dgst", "-sha256", "-verify", KEYS / "dkim-public.pem", "-signature", folder / "signature", data=covered).returncode == 0


def check(mail):
    """Which kinds of signature a mail has, and whether each is good."""
    mail, found = _crlf(mail), {}
    parsed = message_from_bytes(mail)

    def add(kind, test, *arguments):
        with tempfile.TemporaryDirectory(prefix="sig-") as folder:
            found[kind] = found.get(kind, True) and test(mail, *arguments, Path(folder))
    for part in parsed.walk():
        kind = part.get_content_type()
        if kind == "multipart/signed":
            add(*(("pgp", _pgp) if part.get_param("protocol") == "application/pgp-signature" else ("smime", _smime)), part)
        elif kind == "application/pkcs7-mime" and part.get_param("smime-type") == "signed-data":
            add("smime", _smime, part)
    if parsed["DKIM-Signature"]:
        add("dkim", _dkim)
    return found


def problems(claims, results):
    """Where the counts of the program say more or less than was proven. results: check() of each mail."""
    found, claims = [], claims or {}
    for kind in ("smime", "pgp", "dkim"):
        said = claims.get(kind, {})
        good, bad = (sum(r.get(kind) is value for r in results) for value in (True, False))
        broken = sum(said.get(name, 0) for name in ("invalidBefore", "changedInOutlook", "brokenByConversion"))
        if said.get("verified", 0) != (good if kind == "smime" else 0):
            found.append(f"{kind}: {said.get('verified', 0)} are called verified, and {good} are good")
        if broken > bad:
            found.append(f"{kind}: {broken} are called broken, and only {bad} are")
    return found
