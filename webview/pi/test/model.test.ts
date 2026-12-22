import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { countPatch, filterFuzzy, parsePatch, summarizeTool, toolOutputText } from '../model';

const PATCH = `--- a/src/x.ts
+++ b/src/x.ts
@@ -10,4 +10,5 @@ function f() {
 const a = 1;
-const b = 2;
+const b = 3;
+const c = 4;
 return a;
`;

test('parsePatch: hunks, line numbers, add/del/context', () => {
  const lines = parsePatch(PATCH).filter((l) => l.kind !== 'header');
  assert.equal(lines[0].kind, 'hunk');
  assert.deepEqual(lines.slice(1).map((l) => [l.kind, l.oldLine, l.newLine, l.text]), [
    ['ctx', 10, 10, 'const a = 1;'],
    ['del', 11, undefined, 'const b = 2;'],
    ['add', undefined, 11, 'const b = 3;'],
    ['add', undefined, 12, 'const c = 4;'],
    ['ctx', 12, 13, 'return a;'],
  ]);
  assert.deepEqual(countPatch(PATCH), { add: 2, del: 1 });
});

test('summarizeTool: built-in tools read naturally', () => {
  assert.deepEqual(summarizeTool('read', { path: 'a.ts', offset: 10, limit: 20 }), { icon: 'eye', verb: 'Read', target: 'a.ts', path: 'a.ts', line: 10, meta: 'L10–29' });
  const edit = summarizeTool('edit', { path: 'a.ts', edits: [{}, {}] }, { firstChangedLine: 7 }, { add: 2, del: 1 });
  assert.equal(edit.meta, '+2 −1');
  assert.equal(edit.line, 7);
  assert.equal(summarizeTool('edit', { path: 'a.ts', edits: [{}, {}] }).meta, '2 edits');
  assert.equal(summarizeTool('write', { path: 'n.md', content: 'a\nb\nc' }).meta, '3 lines');
  const bash = summarizeTool('bash', { command: 'npm   test\n  --watch' }, { exit_code: 1 });
  assert.equal(bash.target, 'npm test --watch');
  assert.equal(bash.meta, 'exit 1');
  assert.equal(summarizeTool('bash', { command: 'ls' }, { exit_code: 0 }).meta, undefined);
  assert.equal(summarizeTool('grep', { pattern: 'TODO', path: 'src' }).target, 'TODO  in src');
  assert.deepEqual(summarizeTool('web_search', { query: 'spring bulb guide', n: 5 }), { icon: 'tools', verb: 'web_search', target: 'spring bulb guide' });
});

test('toolOutputText joins text blocks', () => {
  assert.equal(toolOutputText({ content: [{ type: 'text', text: 'a' }, { type: 'image' }, { type: 'text', text: 'b' }] }), 'a\nb');
  assert.equal(toolOutputText(undefined), '');
});

test('filterFuzzy: prefix beats segment beats substring beats subsequence', () => {
  const files = ['src/obsidian/reader.ts', 'src/pi/chat.ts', 'README.md', 'webview/pi/chat.ts', 'test/readme-notes.txt'];
  const r = filterFuzzy(files, 'read', (f) => f);
  assert.equal(r[0], 'README.md');
  assert.ok(r.includes('src/obsidian/reader.ts'));
  assert.deepEqual(filterFuzzy(files, 'pchat', (f) => f).sort(), ['src/pi/chat.ts', 'webview/pi/chat.ts']);
  assert.deepEqual(filterFuzzy(files, '', (f) => f), files);
  assert.deepEqual(filterFuzzy(files, 'zzz', (f) => f), []);
});
