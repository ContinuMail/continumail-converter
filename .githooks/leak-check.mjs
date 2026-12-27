// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

// Looks for private data in files before they leave this computer. The first part only works on the text
// and bytes it is given, so tests can call it. The part that asks git for them is below.
import { gunzipSync, inflateRawSync } from 'node:zlib';

const FORBIDDEN_PREFIXES = [
  'docs/', 'reviews/', '.claude-memory/', '.claude/', '.rules/', '.superpowers/', '.worktrees/', 'testdata/',
  'graphify-out/', '_manualtest/', 'publish-smoke/',
];
const FORBIDDEN_EXACT = [
  'CLAUDE.md', 'todo.md', 'SESSION-HANDOFF.md', '.graphifyignore',
  'fixtures/full-mail-config.json', 'fixtures/takeout-test-config.json',
];

// Files whose CONTENT is fully exempt from scanning: the scanner's own sources/tests, and the
// public hook doc, legitimately contain the patterns it hunts (regexes, sample paths/addresses).
const CONTENT_EXEMPT_PREFIXES = ['.githooks/'];
// Files exempt from the EMAIL scan only — legit third-party / generated addresses, plus
// package manifests where `name@version` (e.g. lodash@4.17.21) looks like an email to the regex.
const EMAIL_EXEMPT = [
  /(^|\/)package-lock\.json$/, /(^|\/)package\.json$/,
  /(^|\/)Cargo\.lock$/, /(^|\/)Cargo\.toml$/,
  /(^|\/)LICENSE/i, /(^|\/)NOTICE/i,
];

// Compressed data has an @ here and there. A made-up match needs more letters around it than real text does.
const EMAIL_IN_BINARY_RE = /[A-Za-z0-9._%+-]{2,64}@[A-Za-z0-9-]{2,}(?:\.[A-Za-z0-9-]{2,})*\.[A-Za-z]{2,}/g;
// 64: the most that RFC 5321 allows before the @. Without a limit a long run of letters takes minutes.
const EMAIL_RE = /[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g;
// `name@version` / asset filenames (e.g. 128x128@2x.png, lodash@4.17.21) match EMAIL_RE but are
// not addresses: skip a match whose "TLD" is a known file/asset/code extension, not a real TLD.
const ASSET_TLD_RE = /\.(?:png|jpe?g|gif|webp|ico|svg|bmp|css|js|mjs|cjs|ts|tsx|jsx|json|md|txt|map|html?|xml|ya?ml|lock)$/i;
// mbox postmark: "From <sender> <weekday> <month> ..." — specific enough to skip prose "From the…".
const MBOX_FROM_RE = /^From \S+ (?:Mon|Tue|Wed|Thu|Fri|Sat|Sun) /m;
const HOME_PATH_RE = /(?:[A-Za-z]:[\\/]Users[\\/]|\/home\/|\/Users\/)/;
const TOKEN_RE = /(?:ghp_[A-Za-z0-9]{36}|gh[oprsu]_[A-Za-z0-9]{36}|sk-[A-Za-z0-9]{20,})/;

export function isForbiddenPath(p) {
  return FORBIDDEN_EXACT.includes(p) || FORBIDDEN_PREFIXES.some((pre) => p === pre.slice(0, -1) || p.startsWith(pre));
}
function isContentExempt(p) { return CONTENT_EXEMPT_PREFIXES.some((pre) => p.startsWith(pre)); }
function isEmailExempt(p) { return EMAIL_EXEMPT.some((re) => re.test(p)); }
function isFixture(p) { return p.startsWith('fixtures/'); }

export function emailAllowed(addr, allowlist) {
  const a = addr.toLowerCase();
  if (allowlist.has(a)) return true;
  const at = a.lastIndexOf('@');
  return at >= 0 && allowlist.has('@' + a.slice(at + 1));
}

// The values in a PST stand side by side without a gap, so an address runs into the one before and after it:
// "SMTPanna@example.comSubject". Here an allowed address or domain with letters around it is allowed too.
function allowedInBinary(addr, allowlist) {
  const a = addr.toLowerCase(), domain = a.slice(a.lastIndexOf('@'));
  return [...allowlist].some((entry) => entry.startsWith('@') ? domain.startsWith(entry) : a.includes(entry));
}

export function scanFiles(files, allowlist) {
  const violations = [];
  for (const { path: p, content, binary } of files) {
    if (isForbiddenPath(p)) { violations.push(`forbidden path staged: ${p}`); continue; }
    if (content == null || isContentExempt(p)) continue;
    // Lines of a binary file mean nothing to a reader.
    const at = (index) => binary ? p : `${p}:${content.slice(0, index).split('\n').length}`;
    const report = (re, what) => { const m = re.exec(content); if (m) violations.push(`${what}: ${at(m.index)}`); };
    if (!isFixture(p)) report(MBOX_FROM_RE, 'mbox "From " envelope outside fixtures/');
    report(HOME_PATH_RE, 'home-directory absolute path');
    report(TOKEN_RE, 'token-like secret');
    if (!isEmailExempt(p)) {
      const seen = new Set();
      for (const m of content.matchAll(binary ? EMAIL_IN_BINARY_RE : EMAIL_RE)) {
        const addr = m[0];
        if (ASSET_TLD_RE.test(addr)) continue;   // asset/version filename, not an email
        if (!seen.has(addr) && !(binary ? allowedInBinary : emailAllowed)(addr, allowlist)) {
          seen.add(addr);
          violations.push(`unallowlisted email address (${addr}): ${at(m.index)}`);
        }
      }
    }
  }
  return violations;
}

// Outlook writes the text of a PST with every byte replaced by another one ("compressible encryption", MS-PST 5.1).
// This table gives the bytes back. It is mpbbI of vendor/PSTFileFormat/NodeDatabse/PSTEncryptionUtils.cs.
export const PST_DECODE = Uint8Array.from(Buffer.from(
  'R/G05gtqckiFTp7r4viUU+C7oALoWgmr2+O6xnzDEN05BZYw9TdggozJE0prHfP7jyaXypEXAcQyLW4xlf/ZI9EAXnncRDsaKMVh' +
  'VyCQPYO5Q75n0kZCdsBtW36yDxYpPKkDVA3aXd/2t8dizY0G02lchtYU96Vmdayx6UUhcAyHn3SkIkxvvx9Wqi6zeDNQsKOSvM8Z' +
  'HKdjyx5NPksbm0/n8O6tOrVZBOpAVSVR5XqJOGhSe/wnrte9+gf0zI5f7zWchCsV1Xc0SbYSCn9xiP2dGEF9k9hYLM7+JK/euDbI' +
  'oYCmmZioLw6BZXPkwqKK1OER0AiLKvLtmmQ/wWz57A==', 'base64'));

// The readable runs in bytes that are not text, one per line: letters of one byte, and of two (UTF-16).
function strings(bytes) {
  const raw = bytes.toString('latin1');
  const wide = (raw.match(/(?:[\t -~]\0){6,}/g) ?? []).map((s) => s.replaceAll('\0', ''));
  return [...(raw.match(/[\t -~]{6,}/g) ?? []), ...wide].join('\n');
}

function zipMembers(bytes) {
  let end = bytes.length - 22;
  while (end >= 0 && bytes.readUInt32LE(end) !== 0x06054b50) end--;
  if (end < 0) throw new Error('no directory');
  const members = [];
  for (let n = bytes.readUInt16LE(end + 10), at = bytes.readUInt32LE(end + 16); n > 0; n--) {
    if (bytes.readUInt32LE(at) !== 0x02014b50) throw new Error('damaged directory');
    const flags = bytes.readUInt16LE(at + 8), method = bytes.readUInt16LE(at + 10), size = bytes.readUInt32LE(at + 20);
    const nameLength = bytes.readUInt16LE(at + 28), local = bytes.readUInt32LE(at + 42);
    if (flags & 1 || (method !== 0 && method !== 8)) throw new Error('encrypted or unknown method');
    const start = local + 30 + bytes.readUInt16LE(local + 26) + bytes.readUInt16LE(local + 28);
    const data = bytes.subarray(start, start + size);
    members.push([bytes.toString('utf8', at + 46, at + 46 + nameLength), method === 8 ? inflateRawSync(data) : data]);
    at += 46 + nameLength + bytes.readUInt16LE(at + 30) + bytes.readUInt16LE(at + 32);
  }
  return members;
}

const UNREADABLE = [[0x37, 0x7a, 0xbc, 0xaf], [0x52, 0x61, 0x72, 0x21], [0xfd, 0x37, 0x7a, 0x58], [0x42, 0x5a, 0x68], [0x28, 0xb5, 0x2f, 0xfd]];   // 7z, rar, xz, bzip2, zstd

// What there is to read in a file: { path, content, binary }, for an archive one for each file in it. An archive
// that cannot be opened gives { path, problem }, because what was not read must not count as clean.
export function partsOf(path, bytes) {
  const begins = (...magic) => magic.every((b, i) => bytes[i] === b);
  try {
    if (begins(0x50, 0x4b, 3, 4)) return [{ path, content: null }, ...zipMembers(bytes).flatMap(([name, data]) => partsOf(`${path} > ${name}`, data))];
    if (begins(0x1f, 0x8b)) return partsOf(`${path} > content`, gunzipSync(bytes));
    if (UNREADABLE.some((magic) => begins(...magic))) throw new Error('unknown archive');
  } catch (e) {
    return [{ path, problem: `cannot look into this archive (${e.message}): ${path}` }];
  }
  // As UTF-8, so that letters such as Æ Ø Å are read as they are.
  if (!bytes.includes(0)) return [{ path, content: bytes.toString('utf8') }];
  const parts = [{ path, content: strings(bytes), binary: true }];
  if (begins(0x21, 0x42, 0x44, 0x4e)) parts.push({ path, content: strings(bytes.map((b) => PST_DECODE[b])), binary: true });
  return parts;
}

// ── git/IO plumbing (not unit-tested; smoke-tested via the wrappers) ──
import { execFileSync } from 'node:child_process';
import { readFileSync, existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const ALLOWLIST_FILE = '.githooks/leak-check-allowlist.txt';
const OVERRIDE_TOKEN = 'I_KNOW_THIS_MAY_LEAK_PII';

function loadAllowlist() {
  const set = new Set();
  if (existsSync(ALLOWLIST_FILE)) {
    for (const raw of readFileSync(ALLOWLIST_FILE, 'utf8').split('\n')) {
      const line = raw.trim();
      if (line && !line.startsWith('#')) set.add(line.toLowerCase());
    }
  }
  return set;
}

const EMPTY_TREE = '4b825dc642cb6eb9a060e54bf8d69288fbee4904';

function git(args, input) {
  return execFileSync('git', args, { input, maxBuffer: Infinity });
}

// Reads `git diff --raw -z` and `git diff-tree --stdin --raw -z`: a commit id, then for each file
// ":<modes> <blobs> <status>" and its path. A merge has one mode and blob per parent before the new one.
function parseRaw(buffer) {
  const tokens = buffer.toString('utf8').split('\0');
  const files = [];
  let commit = '';
  for (let i = 0; i < tokens.length; i++) {
    const token = tokens[i].trim();
    if (!token) continue;
    if (!token.startsWith(':')) { commit = token; continue; }
    const parents = token.match(/^:+/)[0].length;
    const fields = token.slice(parents).split(' ');
    const mode = fields[parents], blob = fields[2 * parents + 1], path = tokens[++i];
    if (mode !== '000000') files.push({ commit, path, blob: mode === '160000' ? null : blob });
  }
  return files;
}

// Every file version that a commit in the range adds or changes. A leak stays in the history when a later
// commit removes it, so comparing only both ends is not enough.
function changedInCommits(revisions) {
  const commits = git(['rev-list', '--reverse', ...revisions]);
  if (!commits.length) return [];
  return parseRaw(git(['diff-tree', '--stdin', '--root', '-r', '-c', '--raw', '-z', '--no-renames', '--no-abbrev'], commits));
}

// The bytes of each blob.
// Throws when git cannot supply a blob: what was not read must not count as clean.
function readBlobs(ids) {
  const blobs = new Map();
  if (!ids.length) return blobs;
  const out = git(['cat-file', '--batch'], ids.join('\n') + '\n');
  let at = 0;
  for (const id of ids) {
    const end = out.indexOf(10, at);
    const [name, type, size] = out.toString('latin1', at, end).split(' ');
    if (name !== id || type !== 'blob') throw new Error(`cannot read blob ${id}`);
    blobs.set(id, out.subarray(end + 1, end + 1 + Number(size)));
    at = end + 2 + Number(size);
  }
  return blobs;
}

function main(argv) {
  if (process.env.CONTINUMAIL_LEAK_CHECK_OVERRIDE === OVERRIDE_TOKEN) {
    console.error(`leak-check: OVERRIDE ACTIVE (${OVERRIDE_TOKEN}) — scan skipped. This may leak PII.`);
    return 0;
  }
  // --range <from>..<to>: every commit in it. --not-on <remote> <commit>: every commit the remote lacks.
  // --tree <commit>: every file in it, also those that did not change.
  let files;
  if (argv.length === 0) {
    files = parseRaw(git(['diff', '--cached', '--raw', '-z', '--no-renames', '--no-abbrev']));
  } else if (argv[0] === '--range' && argv[1]) {
    const [from, to] = argv[1].split('..');
    files = changedInCommits(from === EMPTY_TREE ? [to || 'HEAD'] : [argv[1]]);
  } else if (argv[0] === '--not-on' && argv[2]) {
    files = changedInCommits([argv[2], '--not', `--remotes=${argv[1]}`]);
  } else if (argv[0] === '--tree' && argv[1]) {
    files = parseRaw(git(['diff-tree', '-r', '--raw', '-z', '--no-renames', '--no-abbrev', EMPTY_TREE, argv[1]]));
  } else {
    console.error('usage: leak-check.mjs [--tree <commit> | --range <from>..<to> | --not-on <remote> <commit>]');
    return 2;
  }
  const allowlist = loadAllowlist();
  const blobs = readBlobs([...new Set(files.filter((f) => f.blob && !isForbiddenPath(f.path)).map((f) => f.blob))]);
  const violations = files.flatMap((f) => {
    const bytes = blobs.get(f.blob);
    const parts = bytes ? partsOf(f.path, bytes) : [{ path: f.path, content: null }];
    return parts.flatMap((p) => p.problem ? [p.problem] : scanFiles([p], allowlist))
      .map((v) => (f.commit ? `${v} (commit ${f.commit.slice(0, 9)})` : v));
  });
  if (violations.length) {
    console.error('leak-check FAILED — refusing to proceed:');
    // The log of a check on GitHub is public. File and line are enough to find the address.
    for (const v of violations) console.error('  - ' + (process.env.CI ? v.replace(EMAIL_RE, '<address>') : v));
    console.error(`\nFalse positive? Add the address to ${ALLOWLIST_FILE}, or override (eyes-open):`);
    console.error(`  CONTINUMAIL_LEAK_CHECK_OVERRIDE=${OVERRIDE_TOKEN} git commit ...`);
    return 1;
  }
  return 0;
}

// Run main() only when invoked directly (not when imported by the test).
if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  process.exit(main(process.argv.slice(2)));
}
