// Red squiggles under misspelled words, with suggestions on right-click. The extension host does
// the checking (Hunspell); this finds the prose words on screen, asks about new ones, and caches.
import { EditorState, Extension, RangeSetBuilder, StateEffect } from '@codemirror/state';
import { Decoration, DecorationSet, EditorView, ViewPlugin, ViewUpdate } from '@codemirror/view';
import { syntaxTree } from '@codemirror/language';

export interface SpellHost {
  /** Ask which of these words are misspelled; answer with `spellAnswer`. */
  check(words: string[]): void;
  /** Ask for suggestions; the promise resolves with the host's answer. */
  suggest(word: string): Promise<string[]>;
  addWord(word: string): void;
}

/** Text that isn't prose: code, links' targets, tags, math, HTML, comments. */
const SKIP = new Set([
  'InlineCode',
  'FencedCode',
  'CodeBlock',
  'URL',
  'Autolink',
  'WikiLink',
  'Embed',
  'Tag',
  'InlineMath',
  'DisplayMath',
  'HTMLTag',
  'HTMLBlock',
  'CommentBlock',
  'Comment',
  'ObsidianComment',
  'LinkLabel',
  'LinkTitle',
  'CodeInfo',
]);

const WORD = /\p{L}[\p{L}\p{M}'’]*/gu;

export interface Word {
  from: number;
  to: number;
  word: string;
}

/** Prefixes written with a hyphen (pre-heated, co-owner, non-stick): fine on their own. */
const HYPHEN_PREFIXES = new Set([
  'pre', 'post', 'co', 'non', 'multi', 'semi', 'sub', 'super', 'un', 're', 'inter', 'intra', 'anti', 'self',
  'cross', 'uni', 'bi', 'tri', 'mid', 'meta', 'micro', 'macro', 'mini', 'over', 'under', 'out', 'auto', 'hyper',
  'quasi', 'pseudo', 'neo', 'ex', 'de', 'mis', 'counter', 'extra', 'ultra', 'mono', 'poly', 'trans', 'end',
]);

/** Whether a word is worth checking: skips acronyms, CamelCase, and bits of identifiers/paths. */
function checkable(word: string, before: string, after: string): boolean {
  if (word.length < 2) return false;
  if (after === '-' && HYPHEN_PREFIXES.has(word.toLowerCase())) return false;
  if (/[\u0370-\u03FF\u1F00-\u1FFF]/u.test(word)) return false; // Greek symbols: λ̂, ε, θs
  if (/\p{Lu}/u.test(word.slice(1))) return false; // LaTeX, YAML, iPhone
  if (/[\d_@#/\\]/.test(before) || /[\d_/\\]/.test(after)) return false;
  if (after === '.' || before === '.') return false; // file.md, torch.compile (callers map a sentence-ending '.' to ' ')
  return true;
}

/** The prose words in [from, to), skipping code, links, front matter and the like. */
export function proseWords(state: EditorState, from: number, to: number): Word[] {
  const doc = state.doc;
  const skip: [number, number][] = [];
  // Front matter (Properties).
  if (doc.lines > 1 && doc.line(1).text === '---') {
    for (let i = 2; i <= doc.lines; i++) {
      const t = doc.line(i).text;
      if (t === '---' || t === '...') {
        skip.push([0, doc.line(i).to]);
        break;
      }
    }
  }
  syntaxTree(state).iterate({
    from,
    to,
    enter: (n) => {
      if (SKIP.has(n.name)) {
        skip.push([n.from, n.to]);
        return false;
      }
      return undefined;
    },
  });
  skip.sort((a, b) => a[0] - b[0]);
  const out: Word[] = [];
  let si = 0;
  const startLine = doc.lineAt(from).number;
  const endLine = doc.lineAt(Math.max(from, to - 1)).number;
  for (let ln = startLine; ln <= endLine; ln++) {
    const line = doc.line(ln);
    for (const m of line.text.matchAll(WORD)) {
      let word = m[0].replace(/['’]+$/, '');
      const start = line.from + m.index!;
      const end = start + word.length;
      if (end <= from || start >= to) continue;
      while (si < skip.length && skip[si][1] <= start) si++;
      let skipped = false;
      for (let k = si; k < skip.length && skip[k][0] < end; k++) {
        if (skip[k][1] > start) {
          skipped = true;
          break;
        }
      }
      if (skipped) continue;
      const before = line.text[m.index! - 1] ?? '';
      const afterIdx = m.index! + word.length;
      const after = line.text[afterIdx] ?? '';
      // A '.' after a word only means "identifier" when a letter follows it (file.md, not "end.").
      const dotted = after === '.' && /\p{L}/u.test(line.text[afterIdx + 1] ?? '');
      if (!checkable(word, before, dotted ? '.' : after === '.' ? ' ' : after)) continue;
      word = word.replace(/’/g, "'");
      out.push({ from: start, to: end, word });
    }
  }
  return out;
}

const spellChanged = StateEffect.define<null>();

export interface Spellcheck {
  extension: Extension;
  /** The host's answer to `check`. */
  answer(view: EditorView, bad: string[], ok: string[]): void;
  /** Dictionary or language changed, or checking was switched on/off: forget and ask again. */
  reset(view: EditorView, enabled: boolean): void;
  /** Words the user chose to ignore in this note. */
  isIgnored(word: string): boolean;
}

export function spellcheck(host: SpellHost): Spellcheck {
  /** word → misspelled? (absent: not asked yet) */
  const known = new Map<string, boolean>();
  const asked = new Set<string>();
  const ignored = new Set<string>();
  let enabled = true;

  const plugin = ViewPlugin.fromClass(
    class {
      decorations: DecorationSet = Decoration.none;
      private timer: number | undefined;
      /** True while the user is typing; then the word at the cursor isn't flagged yet. */
      private typing = false;
      constructor(readonly view: EditorView) {
        this.schedule();
      }
      update(u: ViewUpdate) {
        if (u.docChanged) this.typing = u.transactions.some((t) => t.isUserEvent('input') || t.isUserEvent('delete'));
        else if (u.selectionSet) this.typing = false;
        if (u.docChanged || u.viewportChanged || u.selectionSet || u.focusChanged || u.transactions.some((t) => t.effects.some((e) => e.is(spellChanged))) || syntaxTree(u.state) !== syntaxTree(u.startState)) {
          this.decorations = this.build();
          if (u.docChanged || u.viewportChanged) this.schedule();
        }
      }
      schedule() {
        clearTimeout(this.timer);
        this.timer = window.setTimeout(() => this.ask(), 250);
      }
      words(): Word[] {
        const out: Word[] = [];
        for (const r of this.view.visibleRanges) out.push(...proseWords(this.view.state, r.from, r.to));
        return out;
      }
      ask() {
        if (!enabled) return;
        const fresh = new Set<string>();
        for (const w of this.words()) if (!known.has(w.word) && !asked.has(w.word)) fresh.add(w.word);
        if (!fresh.size) return;
        fresh.forEach((w) => asked.add(w));
        host.check([...fresh]);
      }
      build(): DecorationSet {
        if (!enabled) return Decoration.none;
        const b = new RangeSetBuilder<Decoration>();
        const head = this.view.hasFocus && this.typing ? this.view.state.selection.main.head : -1;
        for (const w of this.words()) {
          if (!known.get(w.word) || ignored.has(w.word)) continue;
          if (head >= w.from && head <= w.to) continue; // don't nag about the word being typed
          b.add(w.from, w.to, Decoration.mark({ class: 'lp-misspelled', attributes: { 'data-word': w.word } }));
        }
        return b.finish();
      }
      destroy() {
        clearTimeout(this.timer);
      }
    },
    { decorations: (v) => v.decorations },
  );

  const menu = EditorView.domEventHandlers({
    contextmenu(e, view) {
      if (!enabled) return false;
      // Found from the click position rather than the squiggle element: the right-click's mousedown
      // has already moved the cursor, which can redraw the decorations under the pointer.
      const pos = view.posAtCoords({ x: e.clientX, y: e.clientY });
      if (pos === null) return false;
      const line = view.state.doc.lineAt(pos);
      const hit = proseWords(view.state, line.from, line.to).find((w) => w.from <= pos && w.to >= pos);
      if (!hit || !known.get(hit.word) || ignored.has(hit.word)) return false;
      const word = hit.word;
      e.preventDefault(); // stops VS Code's own webview menu
      void host.suggest(word).then((suggestions) => showMenu(view, e.clientX, e.clientY, hit, suggestions));
      return true;
    },
  });

  function showMenu(view: EditorView, x: number, y: number, w: Word, suggestions: string[]) {
    closeMenu();
    const box = document.createElement('div');
    box.className = 'lp-spell-menu rt-menu';
    const item = (label: string, cls: string, run: () => void) => {
      const d = document.createElement('div');
      d.className = `menu-item ${cls}`;
      d.textContent = label;
      d.addEventListener('mousedown', (ev) => {
        ev.preventDefault();
        closeMenu();
        run();
      });
      box.appendChild(d);
    };
    if (suggestions.length === 0) {
      const d = document.createElement('div');
      d.className = 'menu-item is-disabled';
      d.textContent = 'No suggestions';
      box.appendChild(d);
    }
    for (const s of suggestions) {
      item(s, 'is-suggestion', () => {
        if (view.state.sliceDoc(w.from, w.to).replace(/’/g, "'") !== w.word) return;
        view.dispatch({ changes: { from: w.from, to: w.to, insert: s }, selection: { anchor: w.from + s.length } });
        view.focus();
      });
    }
    const sep = document.createElement('div');
    sep.className = 'menu-separator';
    box.appendChild(sep);
    item('Add to dictionary', '', () => {
      known.set(w.word, false);
      host.addWord(w.word);
      view.dispatch({ effects: spellChanged.of(null) });
    });
    item('Ignore', '', () => {
      ignored.add(w.word);
      view.dispatch({ effects: spellChanged.of(null) });
    });
    document.body.appendChild(box);
    const r = box.getBoundingClientRect();
    box.style.left = `${Math.min(x, window.innerWidth - r.width - 8)}px`;
    box.style.top = `${y + r.height > window.innerHeight - 8 ? Math.max(8, y - r.height) : y}px`;
    setTimeout(() => {
      window.addEventListener('mousedown', onOutside, true);
      window.addEventListener('keydown', closeMenu, true);
      window.addEventListener('scroll', closeMenu, true);
    });
  }
  function onOutside(e: MouseEvent) {
    if (!(e.target as HTMLElement).closest('.lp-spell-menu')) closeMenu();
  }
  function closeMenu() {
    document.querySelectorAll('.lp-spell-menu').forEach((m) => m.remove());
    window.removeEventListener('mousedown', onOutside, true);
    window.removeEventListener('keydown', closeMenu, true);
    window.removeEventListener('scroll', closeMenu, true);
  }

  return {
    extension: [plugin, menu],
    answer(view, bad, ok) {
      for (const w of bad) known.set(w, true);
      for (const w of ok) known.set(w, false);
      for (const w of [...bad, ...ok]) asked.delete(w);
      view.dispatch({ effects: spellChanged.of(null) });
    },
    isIgnored: (word) => ignored.has(word),
    reset(view, on) {
      enabled = on;
      known.clear();
      asked.clear();
      view.dispatch({ effects: spellChanged.of(null) });
      view.plugin(plugin)?.schedule();
    },
  };
}
