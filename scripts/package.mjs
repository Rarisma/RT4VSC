// Builds the .vsix. With a private/ folder (and without --public) it includes the private add-on and
// is named rt4vsc-<version>-private.vsix, so it can't be mistaken for the public one.
import { spawnSync } from 'node:child_process';
import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { withPrivate } from './private.mjs';

const pkg = JSON.parse(readFileSync('package.json', 'utf8'));
const vsce = path.resolve('node_modules/@vscode/vsce/vsce');
const out = path.resolve(`rt4vsc-${pkg.version}${withPrivate ? '-private' : ''}.vsix`);
const pack = (cwd) => {
  const { status } = spawnSync(process.execPath, [vsce, 'package', '--no-dependencies', '--out', out], { cwd, stdio: 'inherit' });
  return status ?? 1;
};

/** Appends arrays and merges objects; array entries with the same id (a walkthrough) are merged. */
function merge(a, b) {
  if (Array.isArray(a) && Array.isArray(b)) {
    const result = [...a];
    for (const item of b) {
      const i = item?.id ? result.findIndex((x) => x?.id === item.id) : -1;
      if (i >= 0) result[i] = merge(result[i], item);
      else result.push(item);
    }
    return result;
  }
  if (a && b && typeof a === 'object' && typeof b === 'object') {
    const result = { ...a };
    for (const [k, v] of Object.entries(b)) result[k] = k in a ? merge(a[k], v) : v;
    return result;
  }
  return b;
}

await import('./notices.mjs');

if (!withPrivate) process.exit(pack('.'));

const stage = mkdtempSync(path.join(tmpdir(), 'rt4vsc-package-'));
try {
  for (const f of ['dist', 'media', 'resources', 'README.md', 'CHANGELOG.md', 'LICENSE', '.vscodeignore']) cpSync(f, path.join(stage, f), { recursive: true });
  cpSync('private/media', path.join(stage, 'media'), { recursive: true });
  const contributes = merge(pkg.contributes, JSON.parse(readFileSync('private/contributes.json', 'utf8')));
  // Built already: the stage has no sources to build from.
  const { 'vscode:prepublish': _, ...scripts } = pkg.scripts;
  writeFileSync(path.join(stage, 'package.json'), JSON.stringify({ ...pkg, scripts, contributes }, null, 2));
  process.exitCode = pack(stage);
} finally {
  rmSync(stage, { recursive: true, force: true });
}
