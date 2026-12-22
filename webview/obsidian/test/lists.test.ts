// Tab / Shift+Tab on list items behave like Obsidian's.
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { EditorSelection, EditorState, TransactionSpec } from '@codemirror/state';
import { ensureSyntaxTree, indentUnit } from '@codemirror/language';
import { commonmarkLanguage, markdown } from '@codemirror/lang-markdown';
import { GFM } from '@lezer/markdown';
import { obsidianSyntax } from '../syntax';
import { indentItems, outdentItems } from '../lists';

/** `|` marks the cursor; `«` and `»` a selection. */
function state(doc: string) {
  let anchor = doc.indexOf('«');
  let head: number;
  let text: string;
  if (anchor >= 0) {
    text = doc.replace('«', '');
    head = text.indexOf('»');
    text = text.replace('»', '');
  } else {
    anchor = head = doc.indexOf('|');
    text = doc.replace('|', '');
  }
  const s = EditorState.create({
    doc: text,
    selection: EditorSelection.single(anchor, head),
    extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] }), indentUnit.of('\t'), EditorState.tabSize.of(4)],
  });
  ensureSyntaxTree(s, text.length, 5000);
  return s.update({}).state; // a state only sees the finished parse after an update
}
const apply = (s: EditorState, spec: TransactionSpec | null) => (spec ? s.update(spec).state.doc.toString() : null);

test('Tab nests an item under the item above, adding no bullet', () => {
  assert.equal(apply(state('- a\n- b|'), indentItems(state('- a\n- b|'))), '- a\n\t- b');
  const s = state('- a\n\t- b\n\t- c|');
  assert.equal(apply(s, indentItems(s)), '- a\n\t- b\n\t\t- c');
});

test('Tab does nothing to a first item, or one already nested one level deeper than the item above', () => {
  for (const doc of ['# Head\n- fir|st\n- second', '- a\n\t- b|', '- on|ly']) {
    const s = state(doc);
    assert.deepEqual(indentItems(s), {}, doc);
    assert.equal(apply(s, indentItems(s)), doc.replace('|', ''));
  }
});

test('an item takes its sub-items and continuation lines with it', () => {
  const s = state('- a\n- b|\n\t- b1\n\t\t- b2\n  more of b\n- c');
  assert.equal(apply(s, indentItems(s)), '- a\n\t- b\n\t\t- b1\n\t\t\t- b2\n\t  more of b\n- c');
  const o = state('- a\n\t- b|\n\t\t- b1\n- c');
  assert.equal(apply(o, outdentItems(o)), '- a\n- b\n\t- b1\n- c');
});

test('Shift+Tab outdents, fixing a stray indented item under a heading', () => {
  const s = state('#### Fruit:\n\t- Apples\n«\t- Pears\n\t- Plums»');
  assert.equal(apply(s, outdentItems(s)), '#### Fruit:\n\t- Apples\n- Pears\n- Plums');
  const top = state('- a|');
  assert.deepEqual(outdentItems(top), {});
  const spaces = state('- a\n    - b|');
  assert.equal(apply(spaces, outdentItems(spaces)), '- a\n- b');
});

test('several selected items indent together; numbered and task items too', () => {
  const s = state('1. a\n«2. b\n3. c»');
  assert.equal(apply(s, indentItems(s)), '1. a\n\t2. b\n\t3. c');
  const t = state('- [ ] a\n- [x] b|');
  assert.equal(apply(t, indentItems(t)), '- [ ] a\n\t- [x] b');
});

test('outside lists and in code, Tab is left to plain indentation', () => {
  assert.equal(indentItems(state('plain |text')), null);
  assert.equal(indentItems(state('```\n- not| a list\n```')), null);
});
