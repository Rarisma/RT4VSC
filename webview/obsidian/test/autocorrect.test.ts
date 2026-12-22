// Autocorrect helpers: case-keeping corrections, what counts as prose, finding double spaces.
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { EditorState } from '@codemirror/state';
import { ensureSyntaxTree } from '@codemirror/language';
import { commonmarkLanguage, markdown } from '@codemirror/lang-markdown';
import { GFM } from '@lezer/markdown';
import { obsidianSyntax } from '../syntax';
import { BUILT_IN, correctionFor, doubleSpaces, inProse } from '../autocorrect';

function state(doc: string) {
  const s = EditorState.create({ doc, extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })] });
  ensureSyntaxTree(s, doc.length, 5000);
  return s.update({}).state; // a state only sees the finished parse after an update
}

test('corrections keep the typed capitalisation', () => {
  assert.equal(correctionFor('teh', BUILT_IN), 'the');
  assert.equal(correctionFor('Teh', BUILT_IN), 'The');
  assert.equal(correctionFor('TEH', BUILT_IN), 'THE');
  assert.equal(correctionFor('dont', BUILT_IN), "don't");
  assert.equal(correctionFor('i', BUILT_IN), 'I');
  assert.equal(correctionFor('I', BUILT_IN), undefined, 'already right');
  assert.equal(correctionFor('the', BUILT_IN), undefined);
  assert.equal(correctionFor('gardenning', { ...BUILT_IN, gardenning: 'gardening' }), 'gardening');
});

test('the built-in list holds no real words', () => {
  for (const w of ['cant', 'wont', 'its', 'were', 'lets', 'ill', 'well', 'hell', 'shell']) assert.ok(!(w in BUILT_IN), w);
});

test('prose excludes code, math, links, tags, tables and front matter', () => {
  const doc = '---\na: b\n---\nplain `code` $x$ [[link]] #tag\n\n| a | b |\n| - | - |\n| c | d |\n\n```\nfenced\n```';
  const s = state(doc);
  const at = (needle: string) => doc.indexOf(needle) + 1;
  assert.ok(inProse(s, at('plain')));
  for (const w of ['a: b', 'code', 'x$', 'link', 'tag', ' c ', 'fenced']) assert.ok(!inProse(s, at(w)), w);
});

test('double spaces between words in prose, not indentation, code or tables', () => {
  const doc = 'one  two   three\n    indented line\n`a  b`\n| x  | y |\n| - | - |\n| 1 | 2 |';
  const s = state(doc);
  const found = doubleSpaces(s).map((r) => [r.from, r.to]);
  assert.deepEqual(found, [
    [4, 5],
    [9, 11],
  ]);
});
