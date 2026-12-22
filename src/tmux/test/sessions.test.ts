import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { age, listSessions, parseSessions } from '../sessions';

test('parses tmux list-sessions output', () => {
  const out = 'build\t1\t0\t1700003600\tnode\nnotes\t3\t1\t1700000000\tbash\n';
  const s = parseSessions(out);
  assert.equal(s.length, 2);
  assert.deepEqual({ ...s[0], created: s[0].created.getTime() }, { name: 'build', windows: 1, attached: 0, created: 1700003600000, command: 'node' });
  assert.equal(s[1].attached, 1);
  assert.deepEqual(parseSessions(''), []);
});

test('missing tmux means no sessions, not an error', async () => {
  assert.deepEqual(await listSessions('/nonexistent/tmux'), []);
});

test('age is short and human', () => {
  const now = new Date(1_000_000_000_000);
  assert.equal(age(new Date(now.getTime() - 30_000), now), 'just now');
  assert.equal(age(new Date(now.getTime() - 5 * 60_000), now), '5m');
  assert.equal(age(new Date(now.getTime() - 3 * 3600_000), now), '3h');
  assert.equal(age(new Date(now.getTime() - 2 * 86400_000), now), '2d');
});
