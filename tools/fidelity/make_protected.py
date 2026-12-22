# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Made the signed and encrypted input.eml files once, with throwaway keys. Needs openssl and gpg.

    python make_protected.py <empty folder>

Writes <case>/input.eml and the public keys there, checks every signature and decryption, and deletes
the private keys. A new run makes new keys and signatures, so the hashes in expected.json change too.
"""

import base64
import hashlib
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path

TEXT = ("Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n"
        "The signed amount is 1,250.00 kr.\r\nBl=C3=A5b=C3=A6r og trailing space =20\r\n").encode()
SECRET = ("Content-Type: text/plain; charset=utf-8\r\n\r\n"
          "The secret amount is 9,875.00 kr.\r\n").encode()


def call(*command, data=b"", env=None):
    result = subprocess.run([str(c) for c in command], input=data, capture_output=True, env=env)
    if result.returncode:
        sys.exit(f"{command[0]} {command[1]} failed: {result.stderr.decode('utf-8', 'replace')}")
    return result.stdout


def head(name, subject, minute):
    return ("X-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\n"
            "Received: from mail.example.com by mx.example.org with ESMTPS id p1;\r\n"
            f"\tTue, 05 Mar 2024 10:{minute}:05 +0100\r\n"
            "From: Anna Example <anna@example.com>\r\nTo: Bo Example <bo@example.org>\r\n"
            f"Subject: {subject}\r\nDate: Tue, 05 Mar 2024 10:{minute}:00 +0100\r\n"
            f"Message-ID: <{name}@example.com>\r\nMIME-Version: 1.0\r\n").encode()


def wrapped(data):
    return re.sub(rb"(.{64})", rb"\1\r\n", base64.b64encode(data)).rstrip(b"\r\n") + b"\r\n"


def opaque(data, kind):
    return (f"Content-Type: application/pkcs7-mime; smime-type={kind}; name=\"smime.p7m\"\r\n"
            "Content-Disposition: attachment; filename=\"smime.p7m\"\r\n"
            "Content-Transfer-Encoding: base64\r\n\r\n").encode() + wrapped(data)


def signed(entity, signature, boundary):
    b = boundary.encode()
    return (b'Content-Type: multipart/signed; protocol="application/pkcs7-signature";\r\n micalg=sha-256; boundary="'
            + b + b'"\r\n\r\nThis is an S/MIME signed message\r\n\r\n--' + b + b"\r\n" + entity + b"\r\n--" + b
            + b"\r\nContent-Type: application/pkcs7-signature; name=\"smime.p7s\"\r\n"
              b"Content-Disposition: attachment; filename=\"smime.p7s\"\r\n"
              b"Content-Transfer-Encoding: base64\r\n\r\n" + wrapped(signature) + b"--" + b + b"--\r\n")


def main(out):
    out.mkdir(parents=True, exist_ok=True)
    if any(out.iterdir()):
        sys.exit(f"{out} is not empty")

    def save(name, data):
        (out / name).mkdir()
        (out / name / "input.eml").write_bytes(data)

    with tempfile.TemporaryDirectory(prefix="keys-") as folder:
        keys = Path(folder)
        key, cert = keys / "key.pem", out / "smime-public.crt"
        call("openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", key, "-out", cert, "-days", "3650",
             "-subj", "/CN=Synthetic Test/emailAddress=anna@example.com", "-addext",
             "subjectAltName=email:anna@example.com", "-addext", "extendedKeyUsage=emailProtection")

        def sign(entity, *extra):
            return call("openssl", "cms", "-sign", "-binary", "-md", "sha256", "-signer", cert, "-inkey", key,
                        "-outform", "DER", *extra, data=entity)

        def encrypt(entity):
            return call("openssl", "cms", "-encrypt", "-binary", "-aes-256-cbc", "-outform", "DER", cert, data=entity)

        def verify(entity, signature):
            (keys / "content").write_bytes(entity)
            call("openssl", "cms", "-verify", "-binary", "-inform", "DER", "-content", keys / "content",
                 "-CAfile", cert, "-purpose", "any", data=signature)

        def decrypt(data):
            return call("openssl", "cms", "-decrypt", "-binary", "-inform", "DER", "-inkey", key, "-recip", cert,
                        data=data)

        signature = sign(TEXT)
        verify(TEXT, signature)
        save("smime-signed", head("smime-signed", "S/MIME signed", 10) + signed(TEXT, signature, "sig1"))
        save("smime-in-list", head("smime-in-list", "S/MIME signed on a list", 11)
             + b'Content-Type: multipart/mixed; boundary="list1"\r\n\r\n--list1\r\n'
             + signed(TEXT, signature, "sig2") + b"\r\n--list1\r\n"
             + b"Content-Type: text/plain; charset=us-ascii\r\nContent-Disposition: inline\r\n\r\n"
             + b"_______________\r\nSynthetic list footer\r\n--list1--\r\n")

        whole = sign(TEXT, "-nodetach")
        if call("openssl", "cms", "-verify", "-binary", "-inform", "DER", "-CAfile", cert, "-purpose", "any",
                data=whole) != TEXT:
            sys.exit("the opaque signature does not hold the text")
        save("smime-opaque", head("smime-opaque", "S/MIME opaque-signed", 12) + opaque(whole, "signed-data"))

        secret = encrypt(SECRET)
        inner = signed(SECRET, sign(SECRET), "sig3")
        both = encrypt(inner)
        if decrypt(secret) != SECRET or decrypt(both) != inner:
            sys.exit("decryption does not return the text")
        save("smime-encrypted", head("smime-encrypted", "S/MIME encrypted", 13) + opaque(secret, "enveloped-data"))
        save("smime-signed-encrypted", head("smime-signed-encrypted", "S/MIME signed then encrypted", 14)
             + opaque(both, "enveloped-data"))

        # DKIM: simple body, relaxed headers (RFC 6376).
        dkim_key = keys / "dkim.pem"
        call("openssl", "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048", "-out", dkim_key)
        (out / "dkim-public.pem").write_bytes(call("openssl", "pkey", "-in", dkim_key, "-pubout"))
        message = head("dkim", "DKIM signed", 15) + b"Content-Type: text/plain; charset=utf-8\r\n"
        body = b"The provider signed  this body.\r\n\r\nTwo  spaces and a blank line count.\r\n"
        fields = {}
        for line in re.sub(rb"\r\n[ \t]+", b" ", message).split(b"\r\n")[:-1]:
            name, _, value = line.partition(b":")
            fields[name.lower()] = re.sub(rb"[ \t]+", b" ", value).strip()
        names = [b"from", b"to", b"subject", b"date", b"message-id"]
        tag = (b"v=1; a=rsa-sha256; c=relaxed/simple; d=example.com; s=test; h=" + b":".join(names) + b"; bh="
               + base64.b64encode(hashlib.sha256(body).digest()) + b"; b=")
        covered = b"".join(n + b":" + fields[n] + b"\r\n" for n in names) + b"dkim-signature:" + tag
        value = call("openssl", "dgst", "-sha256", "-sign", dkim_key, data=covered)
        (keys / "dkim.sig").write_bytes(value)
        call("openssl", "dgst", "-sha256", "-verify", out / "dkim-public.pem", "-signature", keys / "dkim.sig",
             data=covered)
        field = b"DKIM-Signature: " + tag.replace(b"; ", b";\r\n\t") + base64.b64encode(value) + b"\r\n"
        # Unfolding must give exactly the signed form.
        if re.sub(rb"\r\n[ \t]+", b" ", field) != b"DKIM-Signature: " + tag + base64.b64encode(value) + b"\r\n":
            sys.exit("the folded DKIM header differs from the signed one")
        save("dkim", message.replace(b"From: ", field + b"From: ", 1) + b"\r\n" + body)

        # OpenPGP. gpg wants its own home folder.
        home = keys / "gpg"
        home.mkdir(mode=0o700)
        # The gpg in Git for Windows needs a POSIX path here, or its agent does not start.
        where = call("cygpath", "-u", home).decode().strip() if os.name == "nt" else str(home)
        env = dict(os.environ, GNUPGHOME=where)
        gpg = ["gpg", "--batch", "--yes", "--quiet", "--trust-model", "always", "--pinentry-mode", "loopback",
               "--passphrase", ""]
        try:
            call(*gpg, "--quick-generate-key", "Synthetic Test <anna@example.com>", "rsa2048", "sign", "never", env=env)
            fingerprint = re.search(rb"fpr:+([0-9A-F]+):", call("gpg", "--with-colons", "--list-keys", env=env))[1].decode()
            call(*gpg, "--quick-add-key", fingerprint, "rsa2048", "encrypt", "never", env=env)
            (out / "pgp-public.asc").write_bytes(call(*gpg, "--armor", "--export", fingerprint, env=env))
            armored = call(*gpg, "--armor", "--digest-algo", "SHA256", "--detach-sign", data=TEXT, env=env)
            (keys / "pgp.sig").write_bytes(armored)
            (keys / "pgp.txt").write_bytes(TEXT)
            call(*gpg, "--verify", (keys / "pgp.sig").as_posix(), (keys / "pgp.txt").as_posix(), env=env)
            hidden = call(*gpg, "--armor", "--recipient", fingerprint, "--encrypt", data=SECRET, env=env)
            if call(*gpg, "--decrypt", data=hidden, env=env) != SECRET:
                sys.exit("PGP decryption does not return the text")
        finally:
            subprocess.run(["gpgconf", "--kill", "all"], env=env, capture_output=True)

    def lines(data):
        return data.replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")

    save("pgp-signed", head("pgp-signed", "PGP signed", 16)
         + b'Content-Type: multipart/signed; micalg=pgp-sha256;\r\n protocol="application/pgp-signature"; '
         + b'boundary="pgp1"\r\n\r\n--pgp1\r\n' + TEXT
         + b'\r\n--pgp1\r\nContent-Type: application/pgp-signature; name="signature.asc"\r\n'
         + b'Content-Description: OpenPGP digital signature\r\n'
         + b'Content-Disposition: attachment; filename="signature.asc"\r\n\r\n' + lines(armored) + b"\r\n--pgp1--\r\n")
    save("pgp-encrypted", head("pgp-encrypted", "PGP encrypted", 17)
         + b'Content-Type: multipart/encrypted; protocol="application/pgp-encrypted";\r\n boundary="pgp2"\r\n\r\n'
         + b"--pgp2\r\nContent-Type: application/pgp-encrypted\r\n"
         + b"Content-Description: PGP/MIME version identification\r\n\r\nVersion: 1\r\n\r\n--pgp2\r\n"
         + b'Content-Type: application/octet-stream; name="encrypted.asc"\r\n'
         + b"Content-Description: OpenPGP encrypted message\r\n"
         + b'Content-Disposition: inline; filename="encrypted.asc"\r\n\r\n' + lines(hidden) + b"\r\n--pgp2--\r\n")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    main(Path(sys.argv[1]))
