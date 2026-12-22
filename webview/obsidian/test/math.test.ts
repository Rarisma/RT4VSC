// Math editing helpers: finding the math under the cursor and its delimiters.
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { EditorState } from '@codemirror/state';
import { ensureSyntaxTree } from '@codemirror/language';
import { commonmarkLanguage, markdown } from '@codemirror/lang-markdown';
import { GFM } from '@lezer/markdown';
import { obsidianSyntax } from '../syntax';
import { mathAt, stripDelimiters } from '../math';

function at(doc: string) {
  const cursor = doc.indexOf('|');
  const text = doc.replace('|', '');
  const s = EditorState.create({ doc: text, extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })] });
  ensureSyntaxTree(s, s.doc.length, 5000);
  return mathAt(s.update({}).state, cursor); // a state only sees the finished parse after an update
}

test('delimiters', () => {
  assert.deepEqual(stripDelimiters('$x$'), { tex: 'x', display: false });
  assert.deepEqual(stripDelimiters('$$x$$'), { tex: 'x', display: true });
  assert.deepEqual(stripDelimiters('\\(x\\)'), { tex: 'x', display: false });
  assert.deepEqual(stripDelimiters('\\[\nx\n\\]'), { tex: '\nx\n', display: true });
  assert.deepEqual(stripDelimiters('$$'), { tex: '', display: false }, 'an empty $|$ pair');
});

test('finds inline, display and LaTeX-delimited math under the cursor', () => {
  assert.deepEqual(at('loss $L = \\su|m$ ok'), { from: 5, to: 15, tex: 'L = \\sum', display: false, block: false });
  const d = at('text\n\n$$\n\\hat{|x}\n$$\n')!;
  assert.equal(d.tex, '\n\\hat{x}\n');
  assert.equal(d.block, true);
  assert.equal(at('and \\(a|^2\\) here')!.tex, 'a^2');
  assert.equal(at('and \\[a|\\] here')!.display, true);
  assert.equal(at('and \\[a|\\] here')!.block, false, 'display math mid-line gets a tooltip, not a block');
});

test('outside math, or a lone dollar amount, is not math', () => {
  assert.equal(at('plain | text'), null);
  assert.equal(at('costs $5 and| $6'), null);
});
