import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { TOOLS, installFor, versionOf } from '../tools';

const tool = (id: string) => TOOLS.find((t) => t.id === id)!;

test('install hints follow the machine RT4VSC runs on', () => {
  assert.deepEqual(installFor(tool('pandoc'), 'darwin'), { command: 'brew install pandoc' });
  assert.deepEqual(installFor(tool('pandoc'), 'linux'), { command: 'sudo apt install pandoc' });
  assert.equal(installFor(tool('tmux'), 'win32'), undefined);
  assert.ok(installFor(tool('pi'), 'linux')?.url);
});

test('every tool says what it enables and has a way to install on macOS and Linux', () => {
  for (const t of TOOLS) {
    assert.ok(t.enables.length > 0, t.id);
    for (const os of ['darwin', 'linux']) assert.ok(installFor(t, os), `${t.id} on ${os}`);
  }
});

test('version numbers come from the first line of --version output', () => {
  assert.equal(versionOf('pandoc 3.6.1\nFeatures: +server +lua\n'), '3.6.1');
  assert.equal(versionOf('tmux 3.4\n'), '3.4');
  assert.equal(versionOf('tmux 3.3a\n'), '3.3a');
  assert.equal(versionOf('8.0.404\n'), '8.0.404');
  assert.equal(versionOf('no version here'), undefined);
});

test('every walkthrough step has its media file and a way to be checked off', () => {
  const fs = require('node:fs') as typeof import('node:fs');
  const path = require('node:path') as typeof import('node:path');
  const root = path.resolve(__dirname, '../../..');
  const pkg = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8'));
  const commands = new Set(pkg.contributes.commands.map((c: { command: string }) => c.command));
  for (const w of pkg.contributes.walkthroughs) {
    for (const step of w.steps) {
      const media = step.media.markdown ?? step.media.image ?? step.media.svg;
      assert.ok(fs.existsSync(path.join(root, media)), `${step.id}: ${media}`);
      assert.ok(step.completionEvents?.length, step.id);
      // Buttons run our own commands, which must exist.
      for (const [, id] of step.description.matchAll(/\(command:(rt4vsc\.[\w.]+)\)/g)) assert.ok(commands.has(id), `${step.id}: ${id}`);
    }
  }
});
