// Editing a table where it's shown formatted, as in Obsidian: click a cell to edit that cell's
// markdown in place while the rest of the table stays formatted. Tab / Shift+Tab and Enter move
// between cells (adding a row at the end), the arrows move up and down, Escape or a click elsewhere
// finishes. Right-click has the row, column and alignment changes.
//
// The change is written to the note lined up. Before it's applied the new table is rendered, so the
// formatted table is swapped for the new one without showing its markdown in between.
import { EditorView } from '@codemirror/view';
import type { LivePreviewHost } from './livePreview';
import { MenuItem, openMenuAt } from './ribbon';
import { TableAt, applyOp, tableAt, tableMenuItems } from './tables';
import { Table, formatTable, insertRow, setCell } from './tableModel';

const RENDER_WAIT_MS = 800;

/** Row (0 = header) and column of a rendered cell. */
export function cellIndex(cell: HTMLTableCellElement): { row: number; col: number } {
  const tr = cell.parentElement as HTMLTableRowElement;
  const rows = [...tr.closest('table')!.querySelectorAll('tr')];
  return { row: rows.indexOf(tr), col: [...tr.children].indexOf(cell) };
}

function widgetAt(view: EditorView, pos: number): HTMLElement | null {
  for (const el of view.contentDOM.querySelectorAll<HTMLElement>('.lp-widget-table')) {
    if (el.isConnected && view.posAtDOM(el) === pos) return el;
  }
  return null;
}

function tableOf(view: EditorView, widget: HTMLElement): TableAt | null {
  if (!widget.isConnected) return null;
  return tableAt(view.state, view.posAtDOM(widget));
}

/** Writes a changed table, once its rendering is ready (or after a short wait), then calls `then`
 * with the new table's element. `now` skips the wait (saving). */
function commitTable(view: EditorView, host: LivePreviewHost, at: TableAt, table: Table, then?: (widget: HTMLElement | null) => void, now = false): void {
  const src = formatTable(table);
  const before = view.state.sliceDoc(at.from, at.to);
  if (src === before) return then?.(widgetAt(view, at.from));
  const key = `b:${src}`;
  const apply = () => {
    // Bail if the table changed meanwhile (an edit from elsewhere): don't overwrite it.
    if (view.state.sliceDoc(at.from, at.to) !== before) return then?.(null);
    view.dispatch({ changes: { from: at.from, to: at.to, insert: src }, userEvent: 'input.table' });
    requestAnimationFrame(() => then?.(widgetAt(view, at.from)));
  };
  if (now || host.html(key) !== undefined) return apply();
  host.request([{ key, src, inline: false }], []);
  const start = performance.now();
  const wait = () => (host.html(key) !== undefined || performance.now() - start > RENDER_WAIT_MS ? apply() : requestAnimationFrame(wait));
  requestAnimationFrame(wait);
}

type Next = { row: number; col: number; select?: boolean };

let active: CellEditor | null = null;

class CellEditor {
  readonly input: HTMLTextAreaElement;
  private readonly cell: HTMLTableCellElement;
  private readonly saved: string;
  private readonly original: string;
  private done = false;

  constructor(
    private readonly view: EditorView,
    private readonly host: LivePreviewHost,
    readonly widget: HTMLElement,
    private readonly row: number,
    private readonly col: number,
    at: TableAt,
    select: boolean,
  ) {
    this.cell = widget.querySelectorAll('tr')[row].children[col] as HTMLTableCellElement;
    this.saved = this.cell.innerHTML;
    this.original = at.table.rows[row][col];
    this.input = document.createElement('textarea');
    this.input.className = 'rt-cell-input';
    this.input.value = this.original;
    this.input.rows = 1;
    this.input.spellcheck = false;
    this.cell.classList.add('is-editing');
    this.cell.replaceChildren(this.input);
    this.input.focus();
    if (select) this.input.select();
    else this.input.setSelectionRange(this.input.value.length, this.input.value.length);
    this.input.addEventListener('keydown', (e) => this.keydown(e));
    this.input.addEventListener('blur', () => this.finish());
    active = this;
  }

  private keydown(e: KeyboardEvent): void {
    const at = tableOf(this.view, this.widget);
    const rows = at?.table.rows.length ?? 1;
    const cols = at?.table.align.length ?? 1;
    const mod = /Mac/.test(navigator.userAgent) ? e.metaKey : e.ctrlKey;
    const oneLine = !this.input.value.includes('\n');
    let next: Next | 'leave' | null = null;
    if (e.key === 'Tab' && !e.shiftKey) next = this.col + 1 < cols ? { row: this.row, col: this.col + 1, select: true } : { row: this.row + 1, col: 0, select: true };
    else if (e.key === 'Tab') next = this.col > 0 ? { row: this.row, col: this.col - 1, select: true } : this.row > 0 ? { row: this.row - 1, col: cols - 1, select: true } : { row: 0, col: 0, select: true };
    else if (e.key === 'Enter' && !e.shiftKey) next = { row: this.row + 1, col: this.col, select: true };
    else if (e.key === 'ArrowUp' && oneLine && this.row > 0) next = { row: this.row - 1, col: this.col };
    else if (e.key === 'ArrowDown' && oneLine && this.row + 1 < rows) next = { row: this.row + 1, col: this.col };
    else if (e.key === 'Escape') next = 'leave';
    else if (mod && !e.altKey && !e.shiftKey && (e.key === 'b' || e.key === 'i')) {
      this.wrap(e.key === 'b' ? '**' : '*');
    } else return;
    e.preventDefault();
    e.stopPropagation();
    if (next) this.finish(next);
  }

  /** Bold / italic in a cell: wraps the selection (or the empty caret) in the marker. */
  private wrap(mark: string): void {
    const { selectionStart: a, selectionEnd: b, value } = this.input;
    this.input.value = value.slice(0, a) + mark + value.slice(a, b) + mark + value.slice(b);
    this.input.setSelectionRange(a + mark.length, b + mark.length);
  }

  /** Writes the cell, then opens `next` (a new row past the end) or leaves the table. */
  finish(next?: Next | 'leave', now = false): void {
    if (this.done) return;
    this.done = true;
    if (active === this) active = null;
    const at = tableOf(this.view, this.widget);
    const restore = () => {
      this.cell.classList.remove('is-editing');
      if (this.cell.isConnected) this.cell.innerHTML = this.saved;
    };
    if (!at) return restore();
    let table = this.input.value === this.original ? at.table : setCell(at.table, this.row, this.col, this.input.value);
    let target = next && next !== 'leave' ? next : null;
    if (target && target.row >= table.rows.length) table = insertRow(table, table.rows.length);
    if (target) target = { ...target, col: Math.min(target.col, table.align.length - 1) };
    const open = (widget: HTMLElement | null) => {
      if (widget && target) editCell(this.view, this.host, widget, target.row, target.col, target.select);
      else if (next === 'leave') leaveTable(this.view, at);
    };
    if (table === at.table) {
      restore();
      return open(this.widget);
    }
    commitTable(this.view, this.host, at, table, open, now);
  }
}

/** After Escape: the cursor goes below the table, so it stays formatted. The table is looked up
 * again: writing the cell may have changed its length. */
function leaveTable(view: EditorView, before: TableAt): void {
  const at = tableAt(view.state, before.from) ?? before;
  const doc = view.state.doc;
  const pos = at.to < doc.length ? doc.lineAt(at.to + 1).from : at.to;
  view.dispatch({ selection: { anchor: pos }, scrollIntoView: false });
  view.focus();
}

/** Opens the editor on cell (row, col) of a rendered table. */
export function editCell(view: EditorView, host: LivePreviewHost, widget: HTMLElement, row: number, col: number, select = false): boolean {
  const at = tableOf(view, widget);
  if (!at || row >= at.table.rows.length || !widget.querySelectorAll('tr')[row]?.children[col]) return false;
  new CellEditor(view, host, widget, row, col, at, select);
  return true;
}

/** A click on a rendered cell: finish any open cell, then edit this one. */
export function clickCell(view: EditorView, host: LivePreviewHost, widget: HTMLElement, cell: HTMLTableCellElement): boolean {
  const { row, col } = cellIndex(cell);
  if (active?.widget === widget) {
    active.finish({ row, col }); // writes the open cell, then opens this one on the new table
    return true;
  }
  active?.finish();
  return editCell(view, host, widget, row, col);
}

/** Saving with a cell open: write it now, without waiting for the rendering. */
export function finishActiveCell(): void {
  active?.finish(undefined, true);
}

/** Right-click on a rendered cell: rows, columns, alignment, and editing the table's markdown. */
export function cellMenu(view: EditorView, host: LivePreviewHost, widget: HTMLElement, cell: HTMLTableCellElement, x: number, y: number): boolean {
  finishActiveCell();
  const at = tableOf(view, widget);
  if (!at) return false;
  const { row, col } = cellIndex(cell);
  const items: MenuItem[] = tableMenuItems(at.table, row, col, (op) => {
    const now = tableOf(view, widget) ?? at;
    commitTable(view, host, now, applyOp(now.table, op, row, col).table);
  });
  items.push({
    label: 'Edit table as markdown',
    separatorBefore: true,
    run: () => {
      view.dispatch({ selection: { anchor: at.from } });
      view.focus();
    },
  });
  openMenuAt(x, y, items);
  return true;
}
