// Word counts: prose only, per note, per section and for a fragment.
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { analyse, countWords, sectionAt } from '../wordcount';

test('counts prose words, not markup', () => {
  assert.equal(countWords('Some **bold** and _italic_ ==text== here.'), 6);
  assert.equal(countWords('- [ ] one task\n- two\n1. three'), 4);
  assert.equal(countWords('> [!note] Title\n> quoted words'), 3);
  assert.equal(countWords('# A heading'), 2);
});

test('links count their text; embeds, images, comments, footnotes and math do not', () => {
  assert.equal(countWords('see [the paper](http://x.y/z) and [[Folder/Note]] or [[Note|an alias]]'), 8);
  assert.equal(countWords('a ![[img.png]] b ![alt](p.png) c %%hidden words%% d[^1] e $x + y$ f'), 6);
});

test('hyphenated words, contractions and abbreviations are one word each', () => {
  assert.equal(countWords("state-of-the-art isn't e.g. 3.5 T-shirt"), 5);
});

test('skips front matter, code blocks, display math and multi-line comments', () => {
  const doc = '---\ntitle: My Note\ntags: [a]\n---\nOne two.\n\n```py\nnot counted here\n```\n\n$$\nx = y\n$$\n\n%%\nhidden\n%%\nthree four';
  const a = analyse(doc);
  assert.equal(a.words, 4);
});

test('sections nest and include their subsections', () => {
  const doc = 'intro words\n# A\none two\n## A1\nthree\n# B\nfour five six\n```\n# not a heading\n```\n';
  const a = analyse(doc);
  assert.deepEqual(a.sections.map((s) => [s.title, s.level, s.words]), [
    ['A', 1, 5], // A + one two + A1 + three
    ['A1', 2, 2],
    ['B', 1, 4],
  ]);
  assert.equal(a.words, 2 + 5 + 4);
  assert.equal(sectionAt(a, doc.indexOf('three'))!.title, 'A1');
  assert.equal(sectionAt(a, doc.indexOf('one'))!.title, 'A');
  assert.equal(sectionAt(a, 0), undefined, 'before the first heading');
  assert.equal(sectionAt(a, doc.length)!.title, 'B', 'end of the note');
});

test('characters are prose with spaces', () => {
  assert.equal(analyse('**Hi** there').chars, 'Hi there'.length);
});
