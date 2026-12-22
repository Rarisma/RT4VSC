import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { buildPageText, findInPage, matchSpans, normalizeQuery } from '../find';

const items = [
  { str: 'Deep  Residual', hasEOL: false },
  { str: ' ', hasEOL: false },
  { str: 'Learning for Image', hasEOL: true },
  { str: 'Recog-', hasEOL: true },
  { str: 'nition. Deep learning', hasEOL: false },
];

test('buildPageText: lower-cases, collapses whitespace, joins lines and hyphenation', () => {
  const p = buildPageText(items);
  assert.equal(p.text, 'deep residual learning for image recognition. deep learning');
  assert.equal(p.text.length, p.item.length);
  assert.equal(p.text.length, p.offset.length);
});

test('findInPage + matchSpans: a match maps back to item offsets', () => {
  const p = buildPageText(items);
  const ms = findInPage(p, normalizeQuery('  Image   RECOGNITION '), 3);
  assert.equal(ms.length, 1);
  assert.equal(ms[0].page, 3);
  assert.deepEqual(matchSpans(p, ms[0]), [
    { item: 2, from: 13, to: 18 },
    { item: 3, from: 0, to: 5 },
    { item: 4, from: 0, to: 6 },
  ]);
});

test('findInPage: all non-overlapping matches', () => {
  const p = buildPageText(items);
  const ms = findInPage(p, 'deep', 0);
  assert.equal(ms.length, 2);
  assert.deepEqual(matchSpans(p, ms[1]), [{ item: 4, from: 8, to: 12 }]);
  assert.equal(findInPage(p, 'aa', 0).length, 0);
  assert.equal(findInPage(buildPageText([{ str: 'aaaa' }]), 'aa', 0).length, 2);
  assert.equal(findInPage(p, '', 0).length, 0);
});
