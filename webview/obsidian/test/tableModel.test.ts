// Markdown tables: reading, lining up, and changing rows, columns, cells and alignment.
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  cellAt,
  cellSpan,
  deleteColumn,
  deleteRow,
  escapeCell,
  formatTable,
  insertColumn,
  insertRow,
  newTable,
  parseTable,
  setAlign,
  setCell,
  splitRow,
} from '../tableModel';

const lines = (...l: string[]) => l.join('\n');

test('cells split on unescaped pipes only, with or without outer pipes', () => {
  assert.deepEqual(splitRow('| a | b |'), ['a', 'b']);
  assert.deepEqual(splitRow('a | b'), ['a', 'b']);
  assert.deepEqual(splitRow('| [[Note\\|alias]] | x \\| y |'), ['[[Note\\|alias]]', 'x \\| y']);
  assert.deepEqual(splitRow('|  |  |'), ['', '']);
});

test('reads header, alignment and rows, padding short rows', () => {
  const t = parseTable(lines('| Model | Score |', '|:--|--:|', '| Red-Oak | 0.91 |', '| Moss |'))!;
  assert.deepEqual(t.align, ['left', 'right']);
  assert.deepEqual(t.rows, [['Model', 'Score'], ['Red-Oak', '0.91'], ['Moss', '']]);
  assert.equal(parseTable('| not | a table |\n| just text |'), null);
});

test('formats with every column lined up and alignment kept', () => {
  const t = parseTable(lines('| Model | Score |', '|:--|--:|', '| Red-Oak | 0.91 |'))!;
  assert.equal(formatTable(t), lines('| Model   | Score |', '| :------ | ----: |', '| Red-Oak |  0.91 |'));
  const centred = setAlign(t, 0, 'center');
  assert.equal(formatTable(centred).split('\n')[1], '| :-----: | ----: |');
});

test('a quoted table keeps its prefix', () => {
  const t = parseTable(lines('> | a | b |', '> |---|---|', '> | 1 | 2 |'))!;
  assert.equal(t.prefix, '> ');
  assert.equal(formatTable(t), lines('> | a   | b   |', '> | --- | --- |', '> | 1   | 2   |'));
});

test('cellSpan points at the cell text in the formatted table, and cellAt finds it back', () => {
  const t = parseTable(lines('| Model | Score |', '|---|--:|', '| Red-Oak | 0.91 |'))!;
  const out = formatTable(t).split('\n');
  for (const [row, col] of [[0, 0], [0, 1], [1, 0], [1, 1]]) {
    const s = cellSpan(t, row, col);
    assert.equal(out[s.line].slice(s.from, s.to), t.rows[row][col]);
    assert.deepEqual(cellAt(out[s.line], s.line, s.from), { row, col });
  }
  assert.equal(cellAt(out[1], 1, 3).row, -1);
});

test('rows and columns are added and removed; the header and last column stay', () => {
  const t = parseTable(lines('| a | b |', '|---|---|', '| 1 | 2 |'))!;
  assert.deepEqual(insertRow(t, 1).rows, [['a', 'b'], ['', ''], ['1', '2']]);
  assert.deepEqual(insertRow(t, 99).rows.length, 3);
  assert.deepEqual(deleteRow(t, 1).rows, [['a', 'b']]);
  assert.equal(deleteRow(t, 0), t);
  const wider = insertColumn(t, 1);
  assert.deepEqual(wider.rows, [['a', '', 'b'], ['1', '', '2']]);
  assert.deepEqual(wider.align, ['none', 'none', 'none']);
  assert.deepEqual(deleteColumn(t, 0).rows, [['b'], ['2']]);
  assert.equal(deleteColumn(deleteColumn(t, 0), 0).rows[0].length, 1);
});

test('typed pipes are escaped; escaped ones and newlines are handled', () => {
  assert.equal(escapeCell('a | b'), 'a \\| b');
  assert.equal(escapeCell('a \\| b'), 'a \\| b');
  assert.equal(escapeCell(' two\nlines '), 'two lines');
  const t = setCell(parseTable('| a |\n|---|\n| 1 |')!, 1, 0, 'x|y');
  assert.equal(t.rows[1][0], 'x\\|y');
  assert.equal(parseTable(formatTable(t))!.rows[1][0], 'x\\|y');
});

test('a new table has a header and empty rows', () => {
  const t = newTable(3, 2);
  assert.deepEqual(t.rows, [['Column 1', 'Column 2'], ['', ''], ['', '']]);
  assert.equal(formatTable(t).split('\n').length, 4);
});

test('wide characters count double when lining up', () => {
  const t = parseTable('| 名前 | x |\n|---|---|\n| ab | y |')!;
  const out = formatTable(t).split('\n');
  assert.equal(out[0], '| 名前 | x   |');
  assert.equal(out[2], '| ab   | y   |');
  const s = cellSpan(t, 1, 1);
  assert.equal(out[s.line].slice(s.from, s.to), 'y');
});
