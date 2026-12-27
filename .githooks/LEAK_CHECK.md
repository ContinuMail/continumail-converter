# Leak-check pre-commit / pre-push hook

This repository ships a mandatory leak guard (`.githooks/`) that scans **staged** content (and,
on push, every commit leaving your machine, also when a later commit removes the content) and blocks the operation if it finds:

- one of the local files and folders that `.gitignore` lists under "Local development files and generated reports";
- an mbox `From ` envelope outside `fixtures/` (real-mail leak);
- an email address not in `.githooks/leak-check-allowlist.txt`;
- a home-directory absolute path (`C:/Users/…`, `/home/…`);
- an API-token-shaped secret (`ghp_…`, `sk-…`);
- an archive that it cannot open (encrypted or damaged ZIP, 7z, rar, xz, bzip2, zstd).

It also reads the files inside ZIP and gzip archives, the text of PST files, and the readable text in other binary files.

On GitHub the same check runs over every commit of a pull request, and then over all files. The log there is public, so
it names the file and the line, but not the address.

**What it cannot see:** names of people, message texts, phone numbers, text in a picture, compressed text in a PDF, and
text in a PST that is encrypted in another way. Look at such files yourself before you commit them.

## Install (per clone)

```bash
git config core.hooksPath .githooks
```

## False positives

In tests and examples, use the reserved domains `example.com`, `example.net` and `example.org`, which are allowed.
Otherwise add the address (or its `@domain`) to `.githooks/leak-check-allowlist.txt`. Lockfiles and
license files are already exempt from the email scan; the hook's own files (`.githooks/`) are
exempt from content scanning.

## Override (eyes-open only)

```bash
CONTINUMAIL_LEAK_CHECK_OVERRIDE=I_KNOW_THIS_MAY_LEAK_PII git commit ...
```

The override is logged loudly. Use it only when you are certain a match is a false positive.
