// Unit tests: every *.test.ts under src/, webview/ and (if present) private/, plus test/xaml/unit.
// src/ is compiled by tsc into out/; the rest is bundled, as the webview code is ESM for browsers.
import { build } from 'esbuild';
import { spawnSync } from 'node:child_process';
import { existsSync, readdirSync, rmSync } from 'node:fs';
import path from 'node:path';

const find = (dir, suffix) =>
  existsSync(dir)
    ? readdirSync(dir, { recursive: true })
        .map((f) => path.join(dir, f))
        .filter((f) => f.endsWith(suffix) && !f.includes('node_modules'))
    : [];
const run = (...args) => {
  const { status } = spawnSync(process.execPath, args, { stdio: 'inherit' });
  if (status !== 0) process.exit(status ?? 1);
};

rmSync('out', { recursive: true, force: true }); // so deleted tests don't keep running
run('node_modules/typescript/bin/tsc', '-p', '.');

const bundled = [...find('webview', '.test.ts'), ...find('private', '.test.ts')];
await build({
  entryPoints: bundled,
  outdir: 'out/bundled',
  outbase: '.',
  bundle: true,
  platform: 'node',
  format: 'cjs',
  logLevel: 'warning',
});

// The live test needs a Zotero key and writes to a real library: npm run test:live.
const compiled = find('out', '.test.js').filter((f) => !f.endsWith('live.test.js'));
const expected = find('src', '.test.ts').length - 1 + bundled.length;
if (compiled.length !== expected) throw new Error(`Found ${compiled.length} built test files, expected ${expected}`);
run('--test', ...compiled, ...find('test/xaml/unit', '.test.mjs'));
