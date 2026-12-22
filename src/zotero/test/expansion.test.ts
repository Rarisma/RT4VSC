import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { ExpansionMemory, type StateStore } from '../expansion';

function store(initial?: unknown): StateStore & { data: Map<string, unknown> } {
  const data = new Map<string, unknown>(initial === undefined ? [] : [[ExpansionMemory.KEY, initial]]);
  return { data, get: <T>(k: string) => data.get(k) as T | undefined, update: async (k, v) => void data.set(k, v) };
}

test('defaults apply until the user toggles a node', () => {
  const m = new ExpansionMemory(store());
  assert.equal(m.isExpanded('all', true), true);
  assert.equal(m.isExpanded('col:ABC', false), false);
});

test('toggles survive a reload (a new instance over the same storage)', () => {
  const s = store();
  const a = new ExpansionMemory(s);
  a.set('col:ABC', true);
  a.set('all', false);
  const b = new ExpansionMemory(s);
  assert.equal(b.isExpanded('col:ABC', false), true);
  assert.equal(b.isExpanded('all', true), false);
});

test('garbage in storage is ignored', () => {
  assert.equal(new ExpansionMemory(store('nonsense')).isExpanded('x', true), true);
});

test('keeps at most MAX entries, dropping the least recently toggled', () => {
  const s = store();
  const m = new ExpansionMemory(s);
  for (let i = 0; i < ExpansionMemory.MAX + 5; i++) m.set(`col:${i}`, true);
  m.set('col:5', false); // touched again, so it stays
  const saved = s.data.get(ExpansionMemory.KEY) as [string, boolean][];
  assert.equal(saved.length, ExpansionMemory.MAX);
  assert.equal(new ExpansionMemory(s).isExpanded('col:0', false), false);
  assert.equal(new ExpansionMemory(s).isExpanded('col:5', true), false);
  assert.equal(new ExpansionMemory(s).isExpanded(`col:${ExpansionMemory.MAX + 4}`, false), true);
});
