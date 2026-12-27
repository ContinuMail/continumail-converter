// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

// Pure scanner: given staged/changed files, return human-readable leak violations.
// The git/IO plumbing (main) lives below it (added in Task 2) so this part stays unit-testable.

const FORBIDDEN_PREFIXES = [
  'docs/', 'reviews/', '.claude-memory/', '.superpowers/', '.worktrees/', 'testdata/',
];
const FORBIDDEN_EXACT = ['CLAUDE.md', 'todo.md'];

// Files whose CONTENT is fully exempt from scanning: the scanner's own sources/tests, and the
// public hook doc, legitimately contain the patterns it hunts (regexes, sample paths/addresses).
const CONTENT_EXEMPT_PREFIXES = ['.githooks/', 'LEAK_CHECK.md'];
// Files exempt from the EMAIL scan only — legit third-party / generated addresses, plus
// package manifests where `name@version` (e.g. lodash@4.17.21) looks like an email to the regex.
const EMAIL_EXEMPT = [
  /(^|\/)package-lock\.json$/, /(^|\/)package\.json$/,
  /(^|\/)Cargo\.lock$/, /(^|\/)Cargo\.toml$/,
  /(^|\/)LICENSE/i, /(^|\/)NOTICE/i,
];

const EMAIL_RE = /[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g;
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

export function scanFiles(files, allowlist) {
  const violations = [];
  for (const { path: p, content } of files) {
    if (isForbiddenPath(p)) { violations.push(`forbidden path staged: ${p}`); continue; }
    if (content == null || isContentExempt(p)) continue;
    if (!isFixture(p) && MBOX_FROM_RE.test(content))
      violations.push(`mbox "From " envelope outside fixtures/: ${p}`);
    if (HOME_PATH_RE.test(content))
      violations.push(`home-directory absolute path: ${p}`);
    if (TOKEN_RE.test(content))
      violations.push(`token-like secret: ${p}`);
    if (!isEmailExempt(p)) {
      const seen = new Set();
      for (const m of content.matchAll(EMAIL_RE)) {
        const addr = m[0];
        if (ASSET_TLD_RE.test(addr)) continue;   // asset/version filename, not an email
        if (!seen.has(addr) && !emailAllowed(addr, allowlist)) {
          seen.add(addr);
          violations.push(`unallowlisted email address (${addr}): ${p}`);
        }
      }
    }
  }
  return violations;
}

// Binary detection: a NUL byte means git handed us a binary blob; skip content scanning.
export function isBinaryText(text) {
  return text.includes('\u0000');
}

// ── git/IO plumbing (not unit-tested; smoke-tested via the wrappers) ──
import { execFileSync } from 'node:child_process';
import { readFileSync, existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const ALLOWLIST_FILE = '.githooks/leak-check-allowlist.txt';
const OVERRIDE_TOKEN = 'I_KNOW_THIS_MAY_LEAK_PII';
// Skip reading known-binary blobs entirely (no point decoding a 60 MB asset into a JS string;
// also dodges the maxBuffer throw). Content checks don't apply to them anyway.
const BINARY_EXT = /\.(pst|png|ico|jpg|jpeg|gif|webp|exe|dll|psd|zip|gz|pdf|woff2?)$/i;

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

// The text of each blob, as UTF-8 (so Danish/non-ASCII content like Æ Ø Å decodes correctly — those letters
// aren't valid email/path chars, so the ASCII PII patterns are unaffected); null for binary content.
// Throws when git cannot supply a blob: what was not read must not count as clean.
function readBlobs(ids) {
  const texts = new Map();
  if (!ids.length) return texts;
  const out = git(['cat-file', '--batch'], ids.join('\n') + '\n');
  let at = 0;
  for (const id of ids) {
    const end = out.indexOf(10, at);
    const [name, type, size] = out.toString('latin1', at, end).split(' ');
    if (name !== id || type !== 'blob') throw new Error(`cannot read blob ${id}`);
    const bytes = out.subarray(end + 1, end + 1 + Number(size));
    texts.set(id, bytes.includes(0) ? null : bytes.toString('utf8'));
    at = end + 2 + Number(size);
  }
  return texts;
}

function main(argv) {
  if (process.env.CONTINUMAIL_LEAK_CHECK_OVERRIDE === OVERRIDE_TOKEN) {
    console.error(`leak-check: OVERRIDE ACTIVE (${OVERRIDE_TOKEN}) — scan skipped. This may leak PII.`);
    return 0;
  }
  // --range <from>..<to>: every commit in it. --not-on <remote> <commit>: every commit the remote lacks.
  let files;
  if (argv.length === 0) {
    files = parseRaw(git(['diff', '--cached', '--raw', '-z', '--no-renames', '--no-abbrev']));
  } else if (argv[0] === '--range' && argv[1]) {
    const [from, to] = argv[1].split('..');
    files = changedInCommits(from === EMPTY_TREE ? [to || 'HEAD'] : [argv[1]]);
  } else if (argv[0] === '--not-on' && argv[2]) {
    files = changedInCommits([argv[2], '--not', `--remotes=${argv[1]}`]);
  } else {
    console.error('usage: leak-check.mjs [--range <from>..<to> | --not-on <remote> <commit>]');
    return 2;
  }
  const allowlist = loadAllowlist();
  // Don't read known-binary blobs (forbidden-path check still applies via scanFiles on path alone).
  const readable = files.filter((f) => f.blob && !BINARY_EXT.test(f.path));
  const texts = readBlobs([...new Set(readable.map((f) => f.blob))]);
  const wanted = new Set(readable);
  const violations = files.flatMap((f) =>
    scanFiles([{ path: f.path, content: wanted.has(f) ? texts.get(f.blob) : null }], allowlist)
      .map((v) => (f.commit ? `${v} (commit ${f.commit.slice(0, 9)})` : v)));
  if (violations.length) {
    console.error('leak-check FAILED — refusing to proceed:');
    for (const v of violations) console.error('  - ' + v);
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
