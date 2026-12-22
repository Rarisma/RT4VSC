// Folding, as in Obsidian: an arrow left of each heading and each list item with children, shown on
// hover (and always while folded); clicking it collapses the section/children behind a "…" pill.
// Heading sections come from @codemirror/lang-markdown's fold service; list items are added here.
import { EditorState, Extension, StateEffect, StateField } from '@codemirror/state';
import { EditorView, GutterMarker, ViewPlugin, ViewUpdate, gutter, keymap } from '@codemirror/view';
import {
  codeFolding,
  foldEffect,
  foldKeymap,
  foldService,
  foldable,
  foldedRanges,
  syntaxTree,
  unfoldEffect,
} from '@codemirror/language';

/** Where a line's content starts (after its indentation): nested list items begin there. */
function contentStart(state: EditorState, lineFrom: number): number {
  return lineFrom + /^[ \t]*/.exec(state.doc.lineAt(lineFrom).text)![0].length;
}

/** A list item folds its continuation lines and nested items, from the end of its first line. */
export const listItemFold = foldService.of((state, lineStart, lineEnd) => {
  const start = contentStart(state, lineStart);
  const node = syntaxTree(state).resolveInner(start, 1);
  for (let n: typeof node | null = node; n; n = n.parent) {
    if (n.name === 'ListItem') {
      if (n.from < start) return null; // the line is inside an item, not its first line
      // Fold up to the end of the item's last non-blank line.
      let to = n.to;
      while (to > lineEnd && /\s/.test(state.doc.sliceString(to - 1, to))) to--;
      return to > lineEnd ? { from: lineEnd, to } : null;
    }
    if (n.from < start) break;
  }
  return null;
});

/** The first lines (0-based) of every folded range: what gets saved and restored per note. */
export function foldedLines(state: EditorState): number[] {
  const out: number[] = [];
  foldedRanges(state).between(0, state.doc.length, (from) => {
    out.push(state.doc.lineAt(from).number - 1);
  });
  return out;
}

/** Folds the given lines again (after a reload), skipping any that no longer start a section. */
export function restoreFolds(view: EditorView, lines: readonly number[]): void {
  const { doc } = view.state;
  const effects: StateEffect<unknown>[] = [];
  for (const l of lines) {
    if (l < 0 || l >= doc.lines) continue;
    const line = doc.line(l + 1);
    const range = foldable(view.state, line.from, line.to);
    if (range) effects.push(foldEffect.of(range));
  }
  if (effects.length) view.dispatch({ effects });
}

/** Lines that get a fold arrow, as in Obsidian: headings and list items. (lang-markdown also makes
 * every multi-line paragraph, code block and math block foldable; those keep working from the
 * keyboard, but arrows on them would be clutter.) */
export function hasFoldArrow(state: EditorState, lineFrom: number): boolean {
  const start = contentStart(state, lineFrom);
  for (let n: ReturnType<ReturnType<typeof syntaxTree>['resolveInner']> | null = syntaxTree(state).resolveInner(start, 1); n; n = n.parent) {
    if (/^(ATX|Setext)Heading\d$/.test(n.name)) return n.from === start;
    if (n.name === 'ListItem') return n.from === start;
    if (n.from < start) return false;
  }
  return false;
}

// ---- The gutter ---------------------------------------------------------------------------------
const setHover = StateEffect.define<number | null>();
/** The line (its start position) under the mouse, so only that line's arrow shows. */
const hoverLine = StateField.define<number | null>({
  create: () => null,
  update(v, tr) {
    for (const e of tr.effects) if (e.is(setHover)) return e.value;
    return v === null || !tr.docChanged ? v : tr.changes.mapPos(v);
  },
});

class FoldMarker extends GutterMarker {
  constructor(
    readonly open: boolean,
    readonly visible: boolean,
  ) {
    super();
  }
  eq(other: FoldMarker): boolean {
    return other.open === this.open && other.visible === this.visible;
  }
  toDOM(): HTMLElement {
    const el = document.createElement('span');
    el.className = `rt-fold ${this.open ? 'is-open' : 'is-folded'}${this.visible ? ' is-visible' : ''}`;
    el.title = this.open ? 'Fold' : 'Unfold';
    // Same chevron as Obsidian's collapse indicator.
    el.innerHTML =
      '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m6 9 6 6 6-6"/></svg>';
    return el;
  }
}

function folded(state: EditorState, lineFrom: number, lineTo: number): { from: number; to: number } | null {
  let hit: { from: number; to: number } | null = null;
  foldedRanges(state).between(lineFrom, lineTo + 1, (from, to) => {
    if (!hit && from >= lineFrom && from <= lineTo) hit = { from, to };
  });
  return hit;
}

const foldMarkers = gutter({
  class: 'rt-fold-gutter',
  lineMarker(view, line) {
    const isFolded = folded(view.state, line.from, line.to);
    if (isFolded) return new FoldMarker(false, true);
    const hover = view.state.field(hoverLine);
    if (hover === null || hover < line.from || hover > line.to) return null;
    return hasFoldArrow(view.state, line.from) && foldable(view.state, line.from, line.to) ? new FoldMarker(true, true) : null;
  },
  lineMarkerChange: (u: ViewUpdate) =>
    u.startState.field(hoverLine) !== u.state.field(hoverLine) || u.transactions.some((tr) => tr.effects.some((e) => e.is(foldEffect) || e.is(unfoldEffect))),
  initialSpacer: () => new FoldMarker(true, false),
  domEventHandlers: {
    mousedown(view, line) {
      const f = folded(view.state, line.from, line.to);
      if (f) {
        view.dispatch({ effects: unfoldEffect.of(f) });
        return true;
      }
      const range = hasFoldArrow(view.state, line.from) && foldable(view.state, line.from, line.to);
      if (!range) return false;
      view.dispatch({ effects: foldEffect.of(range) });
      return true;
    },
  },
});

/** Tracks which line the mouse is over, in the text or the gutter, to show just that line's arrow.
 * Listens on the whole editor: plugin event observers only see the text, so moving onto the arrow
 * would read as leaving the line. */
const hoverTracker = ViewPlugin.fromClass(
  class {
    private readonly move = (e: MouseEvent) => {
      const v = this.view;
      // By line box (includes a heading's top padding), so moving onto the arrow keeps its line.
      const y = e.clientY - v.documentTop;
      const line = y < 0 || y > v.contentHeight ? null : v.state.doc.lineAt(v.lineBlockAtHeight(y).from).from;
      if (line !== v.state.field(hoverLine)) v.dispatch({ effects: setHover.of(line) });
    };
    private readonly leave = () => {
      if (this.view.state.field(hoverLine) !== null) this.view.dispatch({ effects: setHover.of(null) });
    };
    constructor(readonly view: EditorView) {
      view.dom.addEventListener('mousemove', this.move);
      view.dom.addEventListener('mouseleave', this.leave);
    }
    destroy(): void {
      this.view.dom.removeEventListener('mousemove', this.move);
      this.view.dom.removeEventListener('mouseleave', this.leave);
    }
  },
);

/** Everything folding needs; `onChange` gets the folded lines whenever they change. */
export function folding(onChange: (lines: number[]) => void): Extension {
  let timer: ReturnType<typeof setTimeout> | undefined;
  let last = '';
  const report = (state: EditorState, delay: number) => {
    clearTimeout(timer);
    timer = setTimeout(() => {
      const lines = foldedLines(state);
      const key = lines.join(',');
      if (key !== last) {
        last = key;
        onChange(lines);
      }
    }, delay);
  };
  return [
    listItemFold,
    hoverLine,
    hoverTracker,
    codeFolding({
      placeholderDOM(_view, onclick) {
        const el = document.createElement('span');
        el.className = 'rt-fold-placeholder';
        el.textContent = '…';
        el.title = 'Unfold';
        el.onclick = onclick;
        return el;
      },
    }),
    foldMarkers,
    keymap.of(foldKeymap),
    EditorView.updateListener.of((u) => {
      const toggled = u.transactions.some((tr) => tr.effects.some((e) => e.is(foldEffect) || e.is(unfoldEffect)));
      // Edits above a fold move it, so its saved line needs updating too (debounced: this is per keystroke).
      if (toggled) report(u.state, 0);
      else if (u.docChanged && foldedRanges(u.state).size) report(u.state, 1000);
    }),
  ];
}

