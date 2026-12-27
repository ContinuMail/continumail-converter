// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

// Fails when a built program contains one of the given folders, as bytes or as UTF-16.
//   node tools/check-local-paths.mjs <folder>... -- <file>...
import { readFileSync } from 'node:fs';

const args = process.argv.slice(2), split = args.indexOf('--');
const folders = args.slice(0, split), files = args.slice(split + 1);
if (split < 1 || !files.length) {
  console.error('usage: check-local-paths.mjs <folder>... -- <file>...');
  process.exit(2);
}
const spellings = [...new Set(folders.flatMap((f) => [f, f.replaceAll('\\', '/'), f.replaceAll('\\', '\\\\')]))];
let bad = 0;
for (const file of files) {
  const text = readFileSync(file).toString('latin1').toLowerCase();
  for (const folder of spellings) {
    const plain = folder.toLowerCase();
    const count = [plain, [...plain].join('\0')].reduce((n, s) => n + text.split(s).length - 1, 0);
    if (count) { bad++; console.error(`${file}: ${count} times ${folder}`); }
  }
}
console.log(bad ? 'FAILED' : `${files.length} programs name none of these folders`);
process.exit(bad ? 1 : 0);
