import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { bodyWords, countWords, itemsToLines } from '../readtime';

test('counts words, not punctuation or spacing', () => {
  assert.equal(countWords('Deep  residual learning, for image-recognition (He et al., 2016).'), 9);
  assert.equal(countWords('  —  '), 0);
  assert.equal(countWords("the model's 3 layers"), 4);
  assert.equal(countWords('Ünïcode naïve café'), 3);
});

test('joins pdf.js items into lines', () => {
  const items = [{ str: 'Ref', hasEOL: false }, { str: 'erences', hasEOL: true }, { str: 'x' }, {}];
  assert.deepEqual(itemsToLines(items), ['References', 'x']);
});

const page = (...lines: string[]) => lines;
const body = 'one two three four five';

test('stops counting at the References heading', () => {
  const r = bodyWords([
    page(body, body),
    page(body),
    page(body, '7 References', '[1] A. Author. Some paper. 2020.'),
    page('[2] More references here'),
  ]);
  assert.equal(r.refsPage, 2);
  assert.deepEqual(r.words, [10, 5, 5, 0]);
});

test('recognises the common heading forms', () => {
  for (const h of ['References', 'REFERENCES', 'Bibliography', 'VI. References', '8. References', 'Literature Cited', 'References:']) {
    assert.equal(bodyWords([page(body), page(body), page(h, body)]).refsPage, 2, h);
  }
  // A sentence mentioning references is not a heading.
  assert.equal(bodyWords([page(body), page(body), page('References are listed below', body)]).refsPage, null);
});

test('a contents page listing References early on does not end the count', () => {
  const pages = [page('Contents', 'References'), ...Array.from({ length: 9 }, () => page(body))];
  const r = bodyWords(pages);
  assert.equal(r.refsPage, null);
  assert.equal(r.words[0], 2);
});
