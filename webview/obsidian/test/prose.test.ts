// Prose extraction: the plain text a grammar checker sees, and mapping its offsets back.
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { EditorState } from '@codemirror/state';
import { ensureSyntaxTree } from '@codemirror/language';
import { commonmarkLanguage, markdown } from '@codemirror/lang-markdown';
import { GFM } from '@lezer/markdown';
import { obsidianSyntax } from '../syntax';
import { isMuted, proseBlocks, toNote } from '../prose';

function blocks(doc: string) {
  const s = EditorState.create({ doc, extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })] });
  ensureSyntaxTree(s, doc.length, 5000);
  return proseBlocks(s.update({}).state); // a state only sees the finished parse after an update
}
/** The note text a plain-text range maps back to. */
function back(doc: string, i: number, word: string) {
  const b = blocks(doc)[i];
  const at = b.text.indexOf(word);
  assert.ok(at >= 0, `"${word}" not in "${b.text}"`);
  const r = toNote(b, at, at + word.length)!;
  return doc.slice(r.from, r.to);
}

test('drops emphasis, heading and list markup', () => {
  assert.deepEqual(blocks('# A *big* title\n\n- one **two** ~~three~~ ==four==').map((b) => b.text), ['A big title', 'one two three four']);
});

test('links read as their text; wikilinks as alias or note name', () => {
  assert.equal(blocks('see [the paper](http://x.org "t") now')[0].text, 'see the paper now');
  assert.equal(blocks('see [[Folder/My Note]] and [[Other|that one]] and [[#Heading]]')[0].text, 'see My Note and that one and Heading');
});

test('code, math and tags are stand-ins; images, embeds, comments and footnotes vanish', () => {
  assert.equal(blocks('run `foo()` where $x^2$ is #big').at(0)!.text, 'run foo() where X is #big');
  assert.equal(blocks('a ![i](p.png) b ![[x.png]] c %%secret%% d[^1] e ^blockid')[0].text, 'a b c d e');
});

test('line breaks read as spaces; quote and callout markup is dropped', () => {
  assert.equal(blocks('one\n  two\nthree')[0].text, 'one two three');
  assert.deepEqual(blocks('> [!note] Title here\n> body text\n> more')[0].text, 'Title here body text more');
});

test('skips front matter, code, tables and display math', () => {
  const doc = '---\ntitle: x\n---\n\nText.\n\n```\ncode here\n```\n\n| a | b |\n| - | - |\n| c | d |\n\n$$\nx\n$$\n\nEnd.';
  assert.deepEqual(blocks(doc).map((b) => b.text), ['Text.', 'End.']);
});

test('offsets map back to the note, through removed markup', () => {
  const doc = '- Their **going** to [the libary](u) tomorow';
  assert.equal(back(doc, 0, 'going'), 'going');
  assert.equal(back(doc, 0, 'libary'), 'libary');
  assert.equal(back(doc, 0, 'tomorow'), 'tomorow');
  // A range spanning markup covers the markup too (so a fix there can't be applied blindly).
  assert.equal(back(doc, 0, 'Their going'), 'Their **going');
  const q = '> first line\n> second line';
  assert.equal(back(q, 0, 'second'), 'second');
});

test('stand-ins map to their whole source and count as muted', () => {
  const doc = 'the [[Note|alias]] and $x$ here';
  const b = blocks(doc)[0];
  const at = b.text.indexOf('alias');
  const r = toNote(b, at, at + 5)!;
  assert.equal(doc.slice(r.from, r.to), '[[Note|alias]]');
  assert.ok(isMuted(b, r.from, r.to));
  const t = b.text.indexOf('here');
  const h = toNote(b, t, t + 4)!;
  assert.ok(!isMuted(b, h.from, h.to));
});
