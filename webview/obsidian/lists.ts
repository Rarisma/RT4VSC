// Tab / Shift+Tab on list items, as in Obsidian: an item indents one level under the item above it
// (never deeper, and not at all when there's no item above to nest under), and its sub-items move
// with it. Plain CodeMirror indentation would indent a first item past its parent, which markdown
// then reads as a stray "- " in the paragraph above.
import { EditorState, TransactionSpec, countColumn } from '@codemirror/state';
import { indentUnit, syntaxTree } from '@codemirror/language';
import { EditorView } from '@codemirror/view';

const ITEM = /^([ \t]*)([-*+]|\d+[.)])(?=[ \t]|$)/;

interface Line {
  number: number;
  from: number;
  /** Leading whitespace. */
  ws: string;
  /** Its width in columns. */
  indent: number;
  item: boolean;
  blank: boolean;
}

function info(state: EditorState, n: number): Line {
  const l = state.doc.line(n);
  const ws = /^[ \t]*/.exec(l.text)![0];
  return { number: n, from: l.from, ws, indent: countColumn(ws, state.tabSize), item: ITEM.test(l.text), blank: !l.text.trim() };
}

/** Whether `pos` is in code (where Tab should stay plain indentation). */
function inCode(state: EditorState, pos: number): boolean {
  for (let n: { name: string; parent: any } | null = syntaxTree(state).resolveInner(pos, 1); n; n = n.parent) {
    if (n.name === 'FencedCode' || n.name === 'CodeBlock' || n.name === 'HTMLBlock') return true;
  }
  return false;
}

/** The selected list items (by line number), or null when the selection isn't on list items. */
function selectedItems(state: EditorState): Line[] | null {
  const out: Line[] = [];
  const seen = new Set<number>();
  for (const r of state.selection.ranges) {
    const a = state.doc.lineAt(r.from).number;
    const b = state.doc.lineAt(r.to).number;
    for (let n = a; n <= b; n++) {
      if (seen.has(n)) continue;
      seen.add(n);
      const l = info(state, n);
      if (l.item) out.push(l);
      else if (!l.blank && n === a) return null; // starts on a non-item line: not a list edit
    }
  }
  if (!out.length || inCode(state, out[0].from)) return null;
  return out;
}

/** The lines belonging to an item: it, its continuation lines and its sub-items. */
function subtree(state: EditorState, item: Line): Line[] {
  const lines = [item];
  for (let n = item.number + 1; n <= state.doc.lines; n++) {
    const l = info(state, n);
    if (l.blank) {
      // A blank line inside the item only if something indented under it follows.
      const next = n < state.doc.lines ? info(state, n + 1) : null;
      if (next && !next.blank && next.indent > item.indent) continue;
      break;
    }
    if (l.indent <= item.indent) break;
    lines.push(l);
  }
  return lines;
}

/** The nearest item above `item` at its level or shallower, within the same list. */
function itemAbove(state: EditorState, item: Line): Line | null {
  for (let n = item.number - 1; n >= 1; n--) {
    const l = info(state, n);
    if (l.blank) continue;
    if (!l.item) {
      if (l.indent > 0) continue; // a continuation line of an item above
      return null; // a paragraph or heading: the list starts below it
    }
    if (l.indent <= item.indent) return l;
  }
  return null;
}

function removeUnit(ws: string, state: EditorState): string {
  if (ws.endsWith('\t')) return ws.slice(0, -1);
  const spaces = /( *)$/.exec(ws)![1].length;
  return ws.slice(0, ws.length - Math.min(spaces, state.tabSize));
}

/** Tab: indents the selected items (with their sub-items) one level, if they can nest. Returns
 * null when the selection isn't on list items (so plain indentation applies). */
export function indentItems(state: EditorState): TransactionSpec | null {
  const items = selectedItems(state);
  if (!items) return null;
  const first = items[0];
  const above = itemAbove(state, first);
  // Only an item with a sibling above it can become that sibling's child.
  if (!above || above.indent < first.indent) return {};
  const unit = state.facet(indentUnit);
  const lines = new Map<number, Line>();
  for (const it of items) for (const l of subtree(state, it)) lines.set(l.number, l);
  const changes = [...lines.values()]
    .filter((l) => !l.blank)
    .map((l) => ({ from: l.from, to: l.from + l.ws.length, insert: unit + l.ws }));
  return { changes };
}

/** Shift+Tab: outdents the selected items (with their sub-items) one level. Null when the
 * selection isn't on list items. */
export function outdentItems(state: EditorState): TransactionSpec | null {
  const items = selectedItems(state);
  if (!items) return null;
  if (items[0].indent === 0) return {};
  const lines = new Map<number, Line>();
  for (const it of items) for (const l of subtree(state, it)) lines.set(l.number, l);
  const changes = [...lines.values()]
    .filter((l) => !l.blank && l.ws.length)
    .map((l) => ({ from: l.from, to: l.from + l.ws.length, insert: removeUnit(l.ws, state) }));
  return { changes };
}

/** Key handlers: true when the key was handled as a list edit (even one that changes nothing). */
export const listIndent = (view: EditorView): boolean => run(view, indentItems(view.state));
export const listOutdent = (view: EditorView): boolean => run(view, outdentItems(view.state));

function run(view: EditorView, spec: TransactionSpec | null): boolean {
  if (!spec) return false;
  if (spec.changes) view.dispatch(view.state.update(spec, { userEvent: 'input.indent' }));
  return true;
}
