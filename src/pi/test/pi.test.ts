import * as assert from 'node:assert/strict';
import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { test } from 'node:test';
import { JsonlSplitter, PiProcess, PiRecord } from '../rpc';
import { listSessions, sessionDirName, summarize } from '../sessions';

const FAKE = path.join(__dirname, '..', '..', '..', 'src', 'pi', 'test', 'fake-pi.js');

test('JSONL splitting: LF only, CRLF tolerated, U+2028 inside strings kept', () => {
  const lines: string[] = [];
  const s = new JsonlSplitter((l) => lines.push(l));
  s.push('{"a":1}\r\n{"b":"x y"');
  s.push('}\n\n{"c"');
  assert.deepEqual(lines, ['{"a":1}', '{"b":"x y"}']);
  s.push(':3}\n');
  assert.equal(lines.length, 3);
});

test('PiProcess: request/response by id, events, errors and exit', async () => {
  const pi = new PiProcess({ command: process.execPath, args: [FAKE], cwd: os.tmpdir() });
  const events: PiRecord[] = [];
  pi.on('event', (e: PiRecord) => events.push(e));
  pi.start();
  const state = await pi.request<{ sessionId: string }>('get_state');
  assert.equal(state.sessionId, 's1');
  const settled = new Promise<void>((r) => pi.on('event', (e: PiRecord) => e.type === 'agent_settled' && r()));
  assert.deepEqual(await pi.request('prompt', { message: 'hi' }), { disposition: 'started' });
  await settled;
  const delta = events.find((e) => e.type === 'message_update') as any;
  assert.equal(delta.assistantMessageEvent.delta, 'echo:hi end');
  await assert.rejects(pi.request('fail'), /nope/);
  const exited = new Promise<number | null>((r) => pi.on('exit', (code: number | null) => r(code)));
  const pending = pi.request('die');
  assert.equal(await exited, 3);
  await assert.rejects(pending, /exited/);
  assert.equal(pi.running, false);
});

test('PiProcess: a missing executable reports an exit with an error', async () => {
  const pi = new PiProcess({ command: '/nonexistent/pi', args: [], cwd: os.tmpdir() });
  const err = new Promise<Error | undefined>((r) => pi.on('exit', (_c: unknown, _s: unknown, e?: Error) => r(e)));
  pi.start();
  assert.match(String((await err)?.message), /Couldn't start/);
});

test('session listing: per-folder directory, names, first prompt, newest first', () => {
  assert.equal(sessionDirName('/Users/me/Repos/project'), '--Users-me-Repos-project--');
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'pi-sessions-'));
  const dir = path.join(root, sessionDirName('/proj'));
  fs.mkdirSync(dir);
  const write = (name: string, lines: object[], mtime: number) => {
    const f = path.join(dir, name);
    fs.writeFileSync(f, lines.map((l) => JSON.stringify(l)).join('\n') + '\n');
    fs.utimesSync(f, mtime, mtime);
    return f;
  };
  write('2026-01-01_a.jsonl', [
    { type: 'session', version: 3, id: 'a', timestamp: '2026-01-01T00:00:00Z', cwd: '/proj' },
    { type: 'message', id: '1', parentId: null, timestamp: 'x', message: { role: 'user', content: 'Fix the   failing\ntests please', timestamp: 1 } },
    { type: 'message', id: '2', parentId: '1', timestamp: 'x', message: { role: 'assistant', content: [] } },
    { type: 'session_info', id: '3', parentId: '2', timestamp: 'x', name: 'Test fixes' },
  ], 1000);
  write('2026-01-02_b.jsonl', [
    { type: 'session', version: 3, id: 'b', timestamp: '2026-01-02T00:00:00Z', cwd: '/proj' },
    { type: 'message', id: '1', parentId: null, timestamp: 'x', message: { role: 'user', content: [{ type: 'text', text: 'Second' }], timestamp: 1 } },
    { type: 'message', id: '2', parentId: '1', timestamp: 'x', message: { role: 'user', content: 'Again', timestamp: 2 } },
  ], 2000);
  write('2026-01-03_empty.jsonl', [{ type: 'session', version: 3, id: 'c', timestamp: '2026-01-03T00:00:00Z', cwd: '/proj' }], 3000);
  const list = listSessions('/proj', root);
  assert.deepEqual(list.map((s) => s.id), ['b', 'a'], 'newest first, empty sessions left out');
  assert.equal(list[1].name, 'Test fixes');
  assert.equal(list[1].firstPrompt, 'Fix the failing tests please');
  assert.equal(list[0].userMessages, 2);
  assert.equal(summarize(path.join(dir, 'missing.jsonl')), undefined);
  assert.deepEqual(listSessions('/elsewhere', root), []);
});
