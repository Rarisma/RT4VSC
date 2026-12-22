// What folds: heading sections (from lang-markdown) and list items with children (ours).
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { EditorState } from '@codemirror/state';
import { foldable, ensureSyntaxTree } from '@codemirror/language';
import { commonmarkLanguage, markdown } from '@codemirror/lang-markdown';
import { GFM } from '@lezer/markdown';
import { obsidianSyntax } from '../syntax';
import { listItemFold } from '../folding';

function state(doc: string) {
  const s = EditorState.create({ doc, extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] }), listItemFold] });
  ensureSyntaxTree(s, s.doc.length, 5000);
  return s.update({}).state; // a state only sees the finished parse after an update
}
/** The folded text for 1-based line `n`, or null if it can't fold. */
function fold(doc: string, n: number): string | null {
  const s = state(doc);
  const line = s.doc.line(n);
  const r = foldable(s, line.from, line.to);
  return r ? s.doc.sliceString(r.from, r.to) : null;
}

const NOTE = `# Garden
## Beds
- Herbs
\t- point one
\t- point two
- Roses
## Tools
- Spade
`;

test('a heading folds its section, up to the next heading of the same level', () => {
  assert.equal(fold(NOTE, 2), '\n- Herbs\n\t- point one\n\t- point two\n- Roses');
  assert.ok(fold(NOTE, 1)!.includes('## Tools'), 'h1 folds everything below it');
});

test('a list item with children folds them; one without children does not', () => {
  assert.equal(fold(NOTE, 3), '\n\t- point one\n\t- point two');
  assert.equal(fold(NOTE, 4), null);
  assert.equal(fold(NOTE, 6), null);
});

test('a wrapped list item continuation folds with its item', () => {
  assert.equal(fold('- first line\n  continued\n- next\n', 1), '\n  continued');
});

test('headings inside fenced code are not foldable', () => {
  assert.equal(fold('```\n# not a heading\ntext\n```\n', 2), null);
});

test('arrows only on headings and list items, not paragraphs or math blocks', async () => {
  const { hasFoldArrow } = await import('../folding');
  const doc = '# H\npara line one\npara line two\n$$\nx\n$$\n- item\n\t- child\n';
  const s = state(doc);
  const at = (n: number) => hasFoldArrow(s, s.doc.line(n).from);
  assert.deepEqual([1, 2, 4, 7, 8].map(at), [true, false, false, true, true]);
});

test('nested list items with children fold too', () => {
  const doc = '- top\n\t- middle\n\t\t- leaf one\n\t\t- leaf two\n\t- other\n';
  assert.equal(fold(doc, 2), '\n\t\t- leaf one\n\t\t- leaf two');
  assert.equal(fold(doc, 3), null);
});
