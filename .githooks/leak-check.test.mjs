// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { scanFiles, isBinaryText } from './leak-check.mjs';

const NONE = new Set();

test('clean source file passes', () => {
  assert.deepEqual(scanFiles([{ path: 'src/Foo.cs', content: 'class Foo {}' }], NONE), []);
});

test('forbidden path prefix is blocked', () => {
  const v = scanFiles([{ path: 'docs/notes.md', content: 'hi' }], NONE);
  assert.equal(v.length, 1);
  assert.match(v[0], /forbidden path/);
});

test('forbidden exact file (CLAUDE.md) is blocked', () => {
  assert.equal(scanFiles([{ path: 'CLAUDE.md', content: 'hi' }], NONE).length, 1);
});

test('mbox From envelope outside fixtures is flagged', () => {
  const v = scanFiles([{ path: 'src/x.txt', content: 'From a@b.com Mon Jan 1 10:00:00 2020\nhi' }], NONE);
  assert.ok(v.some((m) => /mbox "From "/.test(m)));
});

test('mbox From inside fixtures with allowlisted email passes', () => {
  const allow = new Set(['@example.com']);
  const content = 'From a@example.com Mon Jan 1 10:00:00 2020\nSubject: hi';
  assert.deepEqual(scanFiles([{ path: 'fixtures/sample.mbox', content }], allow), []);
});

test('non-allowlisted email is flagged', () => {
  const v = scanFiles([{ path: 'src/x.cs', content: 'contact real.person@gmail.com' }], NONE);
  assert.ok(v.some((m) => /email/.test(m)));
});

test('allowlisted email by domain passes; by exact address passes', () => {
  assert.deepEqual(scanFiles([{ path: 'src/x.cs', content: 'a@example.com' }], new Set(['@example.com'])), []);
  assert.deepEqual(scanFiles([{ path: 'README.md', content: 'noreply@github.com' }], new Set(['noreply@github.com'])), []);
});

test('lockfiles are exempt from the email scan', () => {
  assert.deepEqual(scanFiles([{ path: 'desktop/package-lock.json', content: 'x@gmail.com' }], NONE), []);
});

test('home-directory absolute path is flagged', () => {
  assert.ok(scanFiles([{ path: 'src/x.cs', content: 'var p = "C:/Users/bob/mail";' }], NONE)
    .some((m) => /home-directory/.test(m)));
});

test('token-like secret is flagged', () => {
  const tok = 'ghp_' + 'a'.repeat(36);
  assert.ok(scanFiles([{ path: 'src/x.cs', content: `const t = "${tok}";` }], NONE)
    .some((m) => /token/.test(m)));
});

test('.githooks own files are content-exempt (no self-flagging)', () => {
  const content = 'C:/Users/ /home/ ghp_' + 'a'.repeat(36) + ' real@gmail.com From x@y.com Mon Jan 1 2020';
  assert.deepEqual(scanFiles([{ path: '.githooks/leak-check.mjs', content }], NONE), []);
});

test('null content (binary) is skipped', () => {
  assert.deepEqual(scanFiles([{ path: 'assets/logo.ico', content: null }], NONE), []);
});

test('Danish characters (Æ Ø Å) in clean content do not trip the scanner', () => {
  // ASCII-based PII patterns are unaffected by non-ASCII letters; clean Danish prose passes.
  const content = '// Håndtering af mærkelige tegn: Æ Ø Å æ ø å — ingen lækage her';
  assert.deepEqual(scanFiles([{ path: 'src/Doc.cs', content }], NONE), []);
});

test('a real .dk email is flagged (2-letter TLD is caught)', () => {
  const v = scanFiles([{ path: 'src/x.cs', content: 'kontakt@firma.dk' }], NONE);
  assert.ok(v.some((m) => /email/.test(m)));
});

test('isBinaryText: spaces in text are NOT binary', () => {
  assert.equal(isBinaryText('From a@b.com with spaces'), false);
});

test('asset/version filename (128x128@2x.png) is NOT treated as an email', () => {
  const content = '"icons/128x128@2x.png", "deps": "lodash@4.17.21"';
  assert.deepEqual(scanFiles([{ path: 'desktop/src-tauri/tauri.conf.json', content }], NONE), []);
});

test('a real .com email is still flagged (asset-TLD skip does not over-broaden)', () => {
  assert.ok(scanFiles([{ path: 'src/x.cs', content: 'real@gmail.com' }], NONE)
    .some((m) => /email/.test(m)));
});

test('LEAK_CHECK.md is content-exempt (documents the patterns it would otherwise trip)', () => {
  const content = '- home path like C:/Users/bob and an address a@gmail.com';
  assert.deepEqual(scanFiles([{ path: 'LEAK_CHECK.md', content }], NONE), []);
});

test('isBinaryText: a NUL byte marks content binary', () => {
  assert.equal(isBinaryText('abc\u0000def'), true);
});

// ── The git side, run against a throwaway repository ──
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, writeFileSync, rmSync, renameSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const HOOKS = dirname(fileURLToPath(import.meta.url));
const LEAK = 'private.person@' + 'mail.invalid';

function repo(t) {
  const dir = mkdtempSync(join(tmpdir(), 'leak-check-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  // A hook exports GIT_DIR and friends; they must not point these commands at the real repository.
  const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !k.startsWith('GIT_') && k !== 'CONTINUMAIL_LEAK_CHECK_OVERRIDE'));
  const git = (...a) => execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.com', '-c', 'commit.gpgsign=false', '-c', 'core.autocrlf=false', '-c', 'core.hooksPath=/dev/null', ...a], { cwd: dir, env, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  const put = (name, text) => { mkdirSync(dirname(join(dir, name)), { recursive: true }); writeFileSync(join(dir, name), text); };
  const commit = (m) => { git('add', '-A'); git('commit', '-q', '--allow-empty', '-m', m); return git('rev-parse', 'HEAD'); };
  const check = (...a) => spawnSync('node', [join(HOOKS, 'leak-check.mjs'), ...a], { cwd: dir, env, encoding: 'utf8' });
  git('init', '-q', '-b', 'main');
  put('start.txt', 'start\n'.repeat(40));
  return { dir, env, git, put, commit, check, base: commit('start') };
}

test('range: a clean range passes', (t) => {
  const r = repo(t);
  r.put('a.txt', 'clean'); r.commit('a');
  assert.equal(r.check('--range', `${r.base}..HEAD`).status, 0);
});

test('range: a leak that a later commit removes is still found', (t) => {
  const r = repo(t);
  r.put('s.txt', LEAK); r.commit('add');
  r.put('s.txt', 'gone'); r.commit('remove');
  const out = r.check('--range', `${r.base}..HEAD`);
  assert.equal(out.status, 1);
  assert.match(out.stderr, /s\.txt/);
});

test('range: a file renamed into a forbidden folder is found', (t) => {
  const r = repo(t);
  mkdirSync(join(r.dir, 'docs')); renameSync(join(r.dir, 'start.txt'), join(r.dir, 'docs', 'plan.md')); r.commit('move');
  assert.equal(r.check('--range', `${r.base}..HEAD`).status, 1);
});

test('range: a renamed file is scanned for addresses', (t) => {
  const r = repo(t);
  renameSync(join(r.dir, 'start.txt'), join(r.dir, 'moved.txt'));
  r.put('moved.txt', 'start\n'.repeat(40) + LEAK); r.commit('move');
  assert.equal(r.check('--range', `${r.base}..HEAD`).status, 1);
});

test('range: file names with other letters are scanned', (t) => {
  const r = repo(t);
  r.put('Ærø.txt', LEAK); r.commit('add');
  assert.equal(r.check('--range', `${r.base}..HEAD`).status, 1);
});

test('range: a leak written while merging is found, and commits already outside the range are not repeated', (t) => {
  const r = repo(t);
  r.git('checkout', '-q', '-b', 'side'); r.put('side.txt', 'side'); r.commit('side');
  r.git('checkout', '-q', 'main'); r.put('main.txt', 'main'); const main = r.commit('main');
  r.git('merge', '-q', '--no-commit', '--no-ff', 'side'); r.put('extra.txt', LEAK); r.commit('merge');
  assert.equal(r.check('--range', `${main}..HEAD`).status, 1);
});

test('range: deleting a forbidden file is allowed', (t) => {
  const r = repo(t);
  r.put('docs/old.md', 'old'); const before = r.commit('old');
  rmSync(join(r.dir, 'docs'), { recursive: true }); r.commit('delete');
  assert.equal(r.check('--range', `${before}..HEAD`).status, 0);
});

test('range: from the empty tree means the whole history', (t) => {
  const r = repo(t);
  r.put('s.txt', LEAK); r.commit('add'); r.put('s.txt', 'gone'); r.commit('remove');
  assert.equal(r.check('--range', '4b825dc642cb6eb9a060e54bf8d69288fbee4904..HEAD').status, 1);
});

test('range: an unknown commit fails instead of passing', (t) => {
  assert.notEqual(repo(t).check('--range', `${'1'.repeat(40)}..HEAD`).status, 0);
});

test('range: a missing range fails instead of scanning something else', (t) => {
  assert.notEqual(repo(t).check('--range').status, 0);
});

test('staged: a renamed file is scanned', (t) => {
  const r = repo(t);
  renameSync(join(r.dir, 'start.txt'), join(r.dir, 'moved.txt'));
  r.put('moved.txt', 'start\n'.repeat(40) + LEAK); r.git('add', '-A');
  assert.equal(r.check().status, 1);
});

test('pre-push: a new branch is scanned from the first commit the remote lacks', (t) => {
  const r = repo(t);
  const push = (sha) => spawnSync('sh', [join(HOOKS, 'pre-push').replaceAll('\\', '/'), 'origin', 'url'], { cwd: r.dir, env: r.env, encoding: 'utf8',
    input: `refs/heads/new ${sha} refs/heads/new ${'0'.repeat(40)}\n` }).status;
  r.put('old.txt', LEAK); r.git('update-ref', 'refs/remotes/origin/main', r.commit('already public'));
  r.put('old.txt', 'gone'); assert.equal(push(r.commit('clean')), 0);
  r.put('s.txt', LEAK); r.commit('first'); r.put('t.txt', 'clean');
  assert.equal(push(r.commit('second')), 1);
});
