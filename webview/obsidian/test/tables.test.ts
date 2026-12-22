// Table keys in the markdown: Tab / Shift+Tab between cells, Enter down a row, and the right-click
// row/column changes. `|` marks the cursor (written as ‸ so it doesn't look like a table pipe).
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { EditorSelection, EditorState, TransactionSpec } from '@codemirror/state';
import { ensureSyntaxTree } from '@codemirror/language';
import { commonmarkLanguage, markdown } from '@codemirror/lang-markdown';
import { GFM } from '@lezer/markdown';
import { obsidianSyntax } from '../syntax';
import { moveCell, nextRow, tableOp } from '../tables';

function state(doc: string): EditorState {
  const at = doc.indexOf('‸');
  const s = EditorState.create({
    doc: doc.replace('‸', ''),
    selection: EditorSelection.single(at),
    extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })],
  });
  ensureSyntaxTree(s, s.doc.length, 5000);
  return s.update({}).state; // a state only sees the finished parse after an update
}
/** The document after the change, with the selection shown as «…» (or ‸ when empty). */
function after(s: EditorState, spec: TransactionSpec | null): string {
  assert.ok(spec, 'expected a change');
  const n = s.update(spec).state;
  const { from, to } = n.selection.main;
  const d = n.doc.toString();
  return from === to ? d.slice(0, from) + '‸' + d.slice(from) : d.slice(0, from) + '«' + d.slice(from, to) + '»' + d.slice(to);
}

const T = '| Model | Score |\n|---|---|\n| Red-Oak | 0.91 |';

test('Tab lines the table up and selects the next cell', () => {
  const s = state('| Mo‸del | Score |\n|---|---|\n| Red-Oak | 0.91 |');
  assert.equal(after(s, moveCell(s, 1)), '| Model   | «Score» |\n| ------- | ----- |\n| Red-Oak | 0.91  |');
});

test('Tab wraps to the next row, and adds a row after the last cell', () => {
  const s1 = state('| Model | Sc‸ore |\n|---|---|\n| Red-Oak | 0.91 |');
  assert.match(after(s1, moveCell(s1, 1)), /\| «Red-Oak» \|/);
  const s2 = state(T.replace('0.91', '0.9‸1'));
  assert.equal(after(s2, moveCell(s2, 1)), '| Model   | Score |\n| ------- | ----- |\n| Red-Oak | 0.91  |\n| ‸        |       |');
});

test('Shift+Tab goes back, stopping at the first cell', () => {
  const s = state(T.replace('Red-Oak', 'Red‸-Oak'));
  assert.match(after(s, moveCell(s, -1)), /\| «Score» \|/);
  const first = state(T.replace('Model', 'Mo‸del'));
  assert.match(after(first, moveCell(first, -1)), /^\| «Model» /);
});

test('Enter goes down a column, adding a row at the bottom', () => {
  const s = state(T.replace('Score', 'Sco‸re'));
  assert.match(after(s, nextRow(s)), /\| «0\.91»/);
  const last = state(T.replace('0.91', '0.‸91'));
  assert.equal(after(last, nextRow(last)).split('\n').length, 4);
});

test('Enter on an empty last row leaves the table', () => {
  const s = state('| a | b |\n|---|---|\n| 1 | 2 |\n| ‸ |  |\n\nAfter');
  assert.equal(after(s, nextRow(s)), '| a   | b   |\n| --- | --- |\n| 1   | 2   |\n\n‸After');
  const end = state('| a | b |\n|---|---|\n| 1 | 2 |\n| ‸ |  |');
  assert.equal(after(end, nextRow(end)), '| a   | b   |\n| --- | --- |\n| 1   | 2   |\n\n‸');
});

test('keys do nothing outside a table', () => {
  const s = state('Just ‸text\n\n' + T);
  assert.equal(moveCell(s, 1), null);
  assert.equal(nextRow(s), null);
});

test('right-click changes work at the cursor', () => {
  const s = state(T.replace('0.91', '0.‸91'));
  assert.equal(after(s, tableOp(s, 'colRight')), '| Model   | Score |     |\n| ------- | ----- | --- |\n| Red-Oak | 0.91  | ‸    |');
  assert.match(after(s, tableOp(s, 'alignRight')).split('\n')[1], /\| ----: \|$/);
  assert.equal(after(s, tableOp(s, 'deleteRow')).split('\n').length, 2);
});
