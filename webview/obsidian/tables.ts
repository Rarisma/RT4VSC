// Table editing. While a table's markdown is showing (the cursor is in it), Tab / Shift+Tab move
// between cells and Enter moves down a row, adding rows at the end; each move lines the pipes up.
// Row, column and alignment changes (the right-click menu) work the same way. The formatted-table
// cell editor (tableEditor.ts) uses the same operations.
import { EditorSelection, EditorState, Prec, TransactionSpec } from '@codemirror/state';
import { EditorView, keymap } from '@codemirror/view';
import { MenuItem, openMenuAt } from './ribbon';
import { syntaxTree } from '@codemirror/language';
import {
  Align,
  Table,
  cellAt,
  cellSpan,
  deleteColumn,
  deleteRow,
  formatTable,
  insertColumn,
  insertRow,
  parseTable,
  setAlign,
} from './tableModel';

export interface TableAt {
  /** Start of the table's first line and end of its last. */
  from: number;
  to: number;
  table: Table;
}

/** The table at a position, if the position is inside one. */
export function tableAt(state: EditorState, pos: number): TableAt | null {
  for (const side of [-1, 1] as const) {
    for (let n: ReturnType<typeof syntaxTree>['topNode'] | null = syntaxTree(state).resolveInner(pos, side); n; n = n.parent) {
      if (n.name !== 'Table') continue;
      const from = state.doc.lineAt(n.from).from;
      const to = state.doc.lineAt(n.to).to;
      const table = parseTable(state.sliceDoc(from, to));
      return table ? { from, to, table } : null;
    }
  }
  return null;
}

/** The cell the cursor is in: row 0 is the header; the delimiter row counts as the header. */
export function cursorCell(state: EditorState, at: TableAt, pos: number): { row: number; col: number } {
  const line = state.doc.lineAt(pos);
  const index = line.number - state.doc.lineAt(at.from).number;
  const c = cellAt(line.text, index, pos - line.from);
  return { row: Math.max(0, c.row), col: Math.min(c.col, at.table.align.length - 1) };
}

/** The change that replaces the table with `table`, lined up, selecting cell (row, col)'s text. */
export function writeTable(at: TableAt, table: Table, row: number, col: number, userEvent = 'input.table'): TransactionSpec {
  const text = formatTable(table);
  const span = cellSpan(table, row, col);
  const lines = text.split('\n');
  let base = at.from;
  for (let i = 0; i < span.line; i++) base += lines[i].length + 1;
  return {
    changes: { from: at.from, to: at.to, insert: text },
    selection: EditorSelection.range(base + span.from, base + span.to),
    scrollIntoView: true,
    userEvent,
  };
}

/** Tab / Shift+Tab: the next or previous cell, adding a row after the last cell. */
export function moveCell(state: EditorState, dir: 1 | -1): TransactionSpec | null {
  const pos = state.selection.main.head;
  const at = tableAt(state, pos);
  if (!at) return null;
  let { table } = at;
  let { row, col } = cursorCell(state, at, pos);
  const cols = table.align.length;
  col += dir;
  if (col >= cols) {
    col = 0;
    row++;
  } else if (col < 0) {
    if (row === 0) col = 0;
    else {
      col = cols - 1;
      row--;
    }
  }
  if (row >= table.rows.length) table = insertRow(table, table.rows.length);
  return writeTable(at, table, row, col);
}

/** Enter: the same column one row down, adding a row at the bottom. On an empty last row, leaves
 * the table instead: the row goes and the cursor lands below, after the blank line a table needs. */
export function nextRow(state: EditorState): TransactionSpec | null {
  const pos = state.selection.main.head;
  const at = tableAt(state, pos);
  if (!at) return null;
  let { table } = at;
  const { row, col } = cursorCell(state, at, pos);
  const last = row === table.rows.length - 1;
  if (last && row >= 1 && table.rows[row].every((c) => !c)) {
    const text = formatTable(deleteRow(table, row)) + '\n\n';
    const after = /^\n{0,2}/.exec(state.sliceDoc(at.to, at.to + 2))![0].length; // reuse the blank line
    return {
      changes: { from: at.from, to: at.to + after, insert: text },
      selection: { anchor: at.from + text.length },
      scrollIntoView: true,
      userEvent: 'input.table',
    };
  }
  if (last) table = insertRow(table, table.rows.length);
  return writeTable(at, table, row + 1, col);
}

const run = (f: (s: EditorState) => TransactionSpec | null) => (view: EditorView) => {
  const spec = f(view.state);
  if (spec) view.dispatch(spec);
  return !!spec;
};

export type TableOp =
  | 'rowAbove'
  | 'rowBelow'
  | 'colLeft'
  | 'colRight'
  | 'deleteRow'
  | 'deleteCol'
  | 'alignLeft'
  | 'alignCenter'
  | 'alignRight'
  | 'alignNone'
  | 'format';

export const TABLE_OPS: { op: TableOp; label: string; separatorBefore?: boolean }[] = [
  { op: 'rowAbove', label: 'Insert row above' },
  { op: 'rowBelow', label: 'Insert row below' },
  { op: 'colLeft', label: 'Insert column left' },
  { op: 'colRight', label: 'Insert column right' },
  { op: 'deleteRow', label: 'Delete row', separatorBefore: true },
  { op: 'deleteCol', label: 'Delete column' },
  { op: 'alignLeft', label: 'Align column left', separatorBefore: true },
  { op: 'alignCenter', label: 'Align column center' },
  { op: 'alignRight', label: 'Align column right' },
];

/** Applies a row/column/alignment change around cell (row, col); returns the table and where the
 * cursor should go. */
export function applyOp(table: Table, op: TableOp, row: number, col: number): { table: Table; row: number; col: number } {
  const align = (a: Align) => ({ table: setAlign(table, col, a), row, col });
  switch (op) {
    case 'rowAbove':
      return { table: insertRow(table, Math.max(1, row)), row: Math.max(1, row), col };
    case 'rowBelow':
      return { table: insertRow(table, row + 1), row: row + 1, col };
    case 'colLeft':
      return { table: insertColumn(table, col), row, col };
    case 'colRight':
      return { table: insertColumn(table, col + 1), row, col: col + 1 };
    case 'deleteRow': {
      const t = deleteRow(table, row);
      return { table: t, row: Math.min(row, t.rows.length - 1), col };
    }
    case 'deleteCol': {
      const t = deleteColumn(table, col);
      return { table: t, row, col: Math.min(col, t.align.length - 1) };
    }
    case 'alignLeft':
      return align('left');
    case 'alignCenter':
      return align('center');
    case 'alignRight':
      return align('right');
    case 'alignNone':
      return align('none');
    case 'format':
      return { table, row, col };
  }
}

/** A table change at a position (the cursor by default), in the table's markdown. */
export function tableOp(state: EditorState, op: TableOp, pos = state.selection.main.head): TransactionSpec | null {
  const at = tableAt(state, pos);
  if (!at) return null;
  const { row, col } = cursorCell(state, at, pos);
  const r = applyOp(at.table, op, row, col);
  return writeTable(at, r.table, r.row, r.col);
}

/** The row/column/alignment items for cell (row, col): what can't apply there is left out. */
export function tableMenuItems(table: Table, row: number, col: number, run: (op: TableOp) => void): MenuItem[] {
  const align = table.align[col];
  return TABLE_OPS.filter(({ op }) => !(op === 'deleteRow' && row === 0) && !(op === 'deleteCol' && table.align.length <= 1) && !(op === 'rowAbove' && row === 0)).map(
    ({ op, label, separatorBefore }) => ({
      label,
      separatorBefore,
      checked: (op === 'alignLeft' && align === 'left') || (op === 'alignCenter' && align === 'center') || (op === 'alignRight' && align === 'right'),
      run: () => run(op),
    }),
  );
}

/** Right-click in a table's markdown: the same changes as on the formatted table. */
export const tableMenu = EditorView.domEventHandlers({
  contextmenu(e, view) {
    const pos = view.posAtCoords({ x: e.clientX, y: e.clientY });
    if (pos === null) return false;
    const at = tableAt(view.state, pos);
    if (!at) return false;
    const { row, col } = cursorCell(view.state, at, pos);
    e.preventDefault(); // instead of VS Code's own webview menu
    openMenuAt(
      e.clientX,
      e.clientY,
      tableMenuItems(at.table, row, col, (op) => {
        const spec = tableOp(view.state, op, pos);
        if (spec) view.dispatch(spec);
      }),
    );
    return true;
  },
});

/** The keys, above list indenting and markdown's own Enter. */
export const tableKeys = Prec.highest(
  keymap.of([
    { key: 'Tab', run: run((s) => moveCell(s, 1)), shift: run((s) => moveCell(s, -1)) },
    { key: 'Enter', run: run(nextRow) },
  ]),
);
