// "Insert" and "Format" actions from the right-click menu: tables, lists, callouts, links, etc.
import { EditorSelection, Line, SelectionRange, TransactionSpec } from '@codemirror/state';
import { EditorView } from '@codemirror/view';
import { formatTable, newTable } from './tableModel';
import { openTablePicker } from './tablePicker';

export type InsertKind =
  | 'table'
  | 'task'
  | 'bullet'
  | 'numbered'
  | 'quote'
  | 'callout'
  | 'code'
  | 'math'
  | 'divider'
  | 'wikilink'
  | 'link'
  | 'bold'
  | 'italic'
  | 'strike'
  | 'highlight'
  | 'inlineCode'
  | 'h0'
  | 'h1'
  | 'h2'
  | 'h3'
  | 'h4'
  | 'h5'
  | 'h6';

const LIST_PREFIX = /^(\s*)(?:[-*+] \[.\] |[-*+] |\d+[.)] |> ?)?/;

/** Turns each selected line into a list item / quote of the given kind (replacing any other). */
function prefixLines(view: EditorView, make: (i: number) => string): TransactionSpec {
  const { state } = view;
  const lines: Line[] = [];
  for (const r of state.selection.ranges) {
    for (let n = state.doc.lineAt(r.from).number; n <= state.doc.lineAt(r.to).number; n++) {
      const l = state.doc.line(n);
      if (!lines.some((x) => x.number === n)) lines.push(l);
    }
  }
  const changes = lines.map((l, i) => {
    const m = LIST_PREFIX.exec(l.text)!;
    return { from: l.from + m[1].length, to: l.from + m[0].length, insert: make(i) };
  });
  // A selection stays selected (mapped through the edit) so actions can be repeated on it; a
  // plain cursor goes to the end of its line, after the new marker.
  if (state.selection.ranges.some((r) => !r.empty)) return { changes };
  const last = lines[lines.length - 1];
  const delta = changes.reduce((acc, c) => acc + c.insert.length - (c.to - c.from), 0);
  return { changes, selection: EditorSelection.cursor(last.to + delta) };
}

/** Inserts a block on its own lines: replaces an empty current line, else goes after it. */
function insertBlock(view: EditorView, text: string, cursorOffset: number): TransactionSpec {
  const { state } = view;
  const line = state.doc.lineAt(state.selection.main.head);
  if (!line.text.trim()) {
    const before = line.number > 1 && state.doc.line(line.number - 1).text.trim() ? '\n' : '';
    return {
      changes: { from: line.from, to: line.to, insert: before + text + gapAfter(state, line.number) },
      selection: EditorSelection.cursor(line.from + before.length + cursorOffset),
    };
  }
  const insert = '\n\n' + text + gapAfter(state, line.number);
  return { changes: { from: line.to, insert }, selection: EditorSelection.cursor(line.to + 2 + cursorOffset) };
}

/** A blank line after an inserted block when text follows it: without one, a following paragraph
 * would join the table (or quote) as another row. */
function gapAfter(state: EditorView['state'], lineNumber: number): string {
  return lineNumber < state.doc.lines && state.doc.line(lineNumber + 1).text.trim() ? '\n' : '';
}

/** Inserts a rows × cols table (the header row counted), lined up, with the first heading selected. */
export function insertTable(view: EditorView, rows: number, cols: number): void {
  const text = formatTable(newTable(rows, cols));
  const spec = insertBlock(view, text, 2);
  const at = (spec.selection as SelectionRange).head;
  view.dispatch(view.state.update({ ...spec, selection: EditorSelection.range(at, at + 'Column 1'.length), scrollIntoView: true, userEvent: 'input.table' }));
}

/** Wraps the selection in a marker (or inserts an empty pair with the cursor in the middle). */
function wrap(view: EditorView, open: string, close = open): TransactionSpec {
  return view.state.changeByRange((r) => {
    const before = view.state.sliceDoc(r.from - open.length, r.from);
    const after = view.state.sliceDoc(r.to, r.to + close.length);
    if (before === open && after === close) {
      return {
        changes: [
          { from: r.from - open.length, to: r.from },
          { from: r.to, to: r.to + close.length },
        ],
        range: EditorSelection.range(r.from - open.length, r.to - open.length),
      };
    }
    return {
      changes: [
        { from: r.from, insert: open },
        { from: r.to, insert: close },
      ],
      range: EditorSelection.range(r.from + open.length, r.to + open.length),
    };
  });
}

/** Makes each selected line a heading of `level` (0: plain paragraph), replacing any heading marks. */
function setHeading(view: EditorView, level: number): TransactionSpec {
  const { state } = view;
  const seen = new Set<number>();
  const changes = [];
  for (const r of state.selection.ranges) {
    for (let n = state.doc.lineAt(r.from).number; n <= state.doc.lineAt(r.to).number; n++) {
      if (seen.has(n)) continue;
      seen.add(n);
      const l = state.doc.line(n);
      const m = /^(#{1,6})[ \t]+|^/.exec(l.text)!;
      const mark = level ? '#'.repeat(level) + ' ' : '';
      if (m[0] !== mark) changes.push({ from: l.from, to: l.from + m[0].length, insert: mark });
    }
  }
  return { changes };
}

/** The heading level of the line holding the cursor (0 when it isn't a heading). */
export function headingLevel(view: EditorView): number {
  const line = view.state.doc.lineAt(view.state.selection.main.head);
  return /^(#{1,6})[ \t]/.exec(line.text)?.[1].length ?? 0;
}

export function insert(view: EditorView, kind: InsertKind): boolean {
  const sel = view.state.sliceDoc(view.state.selection.main.from, view.state.selection.main.to);
  let spec: TransactionSpec;
  switch (kind) {
    case 'table':
      openTablePicker(view);
      return true;
    case 'task':
      spec = prefixLines(view, () => '- [ ] ');
      break;
    case 'bullet':
      spec = prefixLines(view, () => '- ');
      break;
    case 'numbered':
      spec = prefixLines(view, (i) => `${i + 1}. `);
      break;
    case 'quote':
      spec = prefixLines(view, () => '> ');
      break;
    case 'callout': {
      const body = sel ? sel.split('\n').map((l) => `> ${l}`).join('\n') : '> ';
      if (sel) {
        const r = view.state.selection.main;
        const text = `> [!note]\n${body}`;
        spec = { changes: { from: r.from, to: r.to, insert: text }, selection: EditorSelection.cursor(r.from + text.length) };
      } else {
        spec = insertBlock(view, '> [!note]\n> ', '> [!note]\n> '.length);
      }
      break;
    }
    case 'code':
      spec = insertBlock(view, '```\n\n```', 3);
      break;
    case 'math':
      spec = insertBlock(view, '$$\n\n$$', 3);
      break;
    case 'divider':
      spec = insertBlock(view, '---\n', 4);
      break;
    case 'wikilink':
      spec = wrap(view, '[[', ']]');
      break;
    case 'link': {
      const r = view.state.selection.main;
      const isUrl = /^https?:\/\/\S+$/.test(sel);
      const text = isUrl ? `[](${sel})` : `[${sel}]()`;
      const cursor = isUrl ? r.from + 1 : r.from + sel.length + 3;
      spec = { changes: { from: r.from, to: r.to, insert: text }, selection: EditorSelection.cursor(cursor) };
      break;
    }
    case 'bold':
      spec = wrap(view, '**');
      break;
    case 'italic':
      spec = wrap(view, '*');
      break;
    case 'strike':
      spec = wrap(view, '~~');
      break;
    case 'highlight':
      spec = wrap(view, '==');
      break;
    case 'inlineCode':
      spec = wrap(view, '`');
      break;
    case 'h0':
    case 'h1':
    case 'h2':
    case 'h3':
    case 'h4':
    case 'h5':
    case 'h6':
      spec = setHeading(view, Number(kind[1]));
      break;
    default:
      return false;
  }
  view.dispatch(view.state.update(spec, { scrollIntoView: true, userEvent: 'input' }));
  view.focus();
  return true;
}
