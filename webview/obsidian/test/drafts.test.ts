// The unsaved-edit safety net: which drafts get restored, handed over, or dropped.
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { Unconfirmed, hashText, recover } from '../drafts';

const draft = (text: string, baseText: string) => ({ text, base: hashText(baseText), at: 1 });

test('no draft, or a draft equal to the note, does nothing', () => {
  assert.deepEqual(recover(undefined, 'a'), { kind: 'none' });
  assert.deepEqual(recover({ line: 3 }, 'a'), { kind: 'none' });
  assert.deepEqual(recover(draft('same', 'old'), 'same'), { kind: 'none' });
});

test('edits lost on top of an unchanged note are restored', () => {
  // Notes typed after the remote died, window reloaded, note still as last saved.
  const saved = '# Plants\n- Water the ferns\n';
  const typed = saved + '- [3] Repot the basil\n\t- bigger pot\n';
  assert.deepEqual(recover(draft(typed, saved), saved), { kind: 'restore', text: typed });
});

test('a note that changed since the draft is not overwritten', () => {
  const r = recover(draft('mine', 'base'), 'someone else edited this');
  assert.deepEqual(r, { kind: 'conflict', text: 'mine' });
});

test('hash distinguishes texts that differ only in length or one char', () => {
  assert.notEqual(hashText('ab'), hashText('ba'));
  assert.notEqual(hashText(''), hashText('\n'));
  assert.equal(hashText('x'.repeat(5000)), hashText('x'.repeat(5000)));
});

test('acks confirm in order and report the text as of that edit', () => {
  const u = new Unconfirmed<string>();
  const a = u.add('v1', 0);
  const b = u.add('v2', 100);
  const c = u.add('v3', 200);
  assert.equal(u.size, 3);
  assert.equal(u.oldestAge(5000), 5000);
  assert.equal(u.confirm(b), 'v2'); // confirms a too
  assert.equal(u.size, 1);
  assert.equal(u.confirm(a), undefined); // already confirmed
  assert.equal(u.oldestAge(5200), 5000);
  assert.equal(u.confirm(c), 'v3');
  assert.equal(u.size, 0);
  assert.equal(u.oldestAge(9999), 0);
});
