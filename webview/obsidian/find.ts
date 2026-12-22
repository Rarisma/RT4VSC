// Find and replace over the note's markdown, in a small widget floating at the top right like VS
// Code's. It replaces VS Code's generic webview find, which only saw the text currently drawn on
// screen (CodeMirror draws the lines near the viewport) and couldn't replace.
//
// Built on @codemirror/search: its query, highlighting and commands, with our own panel. Matches are
// found in the source, so text inside links, tables or math counts, and selecting a match moves the
// cursor there, which shows that line's markdown and opens a fold around it.
import { EditorState, Extension, StateEffect, StateField } from '@codemirror/state';
import { Decoration, EditorView, Panel, ViewUpdate } from '@codemirror/view';
import {
  SearchQuery,
  closeSearchPanel,
  findNext,
  findPrevious,
  getSearchQuery,
  openSearchPanel,
  replaceAll,
  replaceNext,
  search,
  searchPanelOpen,
  setSearchQuery,
} from '@codemirror/search';

export interface FindOptions {
  caseSensitive: boolean;
  wholeWord: boolean;
  regexp: boolean;
  replaceOpen: boolean;
}

export interface FindHost {
  /** Bottom of the pinned header (and ribbon), in viewport pixels: the widget sits just below it. */
  top(): number;
  /** Options as last left, so toggles survive closing the widget and reloading. */
  options(): Partial<FindOptions> | undefined;
  saveOptions(o: FindOptions): void;
}

export type FindAction = 'find' | 'replace' | 'next' | 'previous';

// ---- Find in selection ------------------------------------------------------------------------
const setScope = StateEffect.define<{ from: number; to: number } | null>();

/** The range "find in selection" is limited to, kept in place as the note is edited. */
const scopeField = StateField.define<{ from: number; to: number } | null>({
  create: () => null,
  update(scope, tr) {
    for (const e of tr.effects) if (e.is(setScope)) return e.value;
    if (!scope || !tr.docChanged) return scope;
    const from = tr.changes.mapPos(scope.from, 1);
    const to = tr.changes.mapPos(scope.to, -1);
    return from < to ? { from, to } : null;
  },
  provide: (f) =>
    EditorView.decorations.from(f, (s) => (s && s.from < s.to ? Decoration.set([Decoration.mark({ class: 'rt-find-scope' }).range(s.from, s.to)]) : Decoration.none)),
});

/** The query filter for "find in selection". One function, so equal queries compare equal. */
export function inScope(_match: string, state: EditorState, from: number, to: number): boolean {
  const s = state.field(scopeField, false);
  return !s || (from >= s.from && to <= s.to);
}

// ---- Pure helpers (unit tested) ---------------------------------------------------------------
export const MAX_COUNT = 9999;

/** How many matches there are, and which one the selection is on (0: none). Stops at MAX_COUNT. */
export function tally(state: EditorState, query: SearchQuery): { total: number; current: number } {
  if (!query.valid) return { total: 0, current: 0 };
  const sel = state.selection.main;
  let total = 0;
  let current = 0;
  const cursor = query.getCursor(state);
  for (let r = cursor.next(); !r.done; r = cursor.next()) {
    total++;
    if (r.value.from === sel.from && r.value.to === sel.to) current = total;
    if (total >= MAX_COUNT) break;
  }
  return { total, current };
}

/** The search text a new find starts with: a short one-line selection, or what was searched last. */
export function seedText(state: EditorState, previous: string): string {
  const sel = state.selection.main;
  if (sel.empty || sel.to - sel.from > 200) return previous;
  const text = state.sliceDoc(sel.from, sel.to);
  return text.includes('\n') ? previous : text;
}

/** The first match at or after `from`, wrapping to the top. */
export function firstMatchFrom(state: EditorState, query: SearchQuery, from: number): { from: number; to: number } | null {
  if (!query.valid) return null;
  let r = query.getCursor(state, from).next();
  if (r.done) r = query.getCursor(state, 0, from).next();
  return r.done ? null : { from: r.value.from, to: r.value.to };
}

/** Why a query can't search, for the counter: an empty box says nothing, a bad regex says so. */
export function problem(spec: { search: string; regexp: boolean }): string | null {
  if (!spec.search) return '';
  if (!spec.regexp) return null;
  try {
    new RegExp(spec.search);
    return null;
  } catch {
    return 'Invalid pattern';
  }
}

// ---- The widget ---------------------------------------------------------------------------------
const svg = (d: string) =>
  `<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">${d}</svg>`;
// Lucide icons, as in the ribbon.
const ICON = {
  expand: '<path d="m9 18 6-6-6-6"/>',
  up: '<path d="m5 12 7-7 7 7"/><path d="M12 19V5"/>',
  down: '<path d="M12 5v14"/><path d="m19 12-7 7-7-7"/>',
  scope:
    '<path d="M3 7V5a2 2 0 0 1 2-2h2"/><path d="M17 3h2a2 2 0 0 1 2 2v2"/><path d="M21 17v2a2 2 0 0 1-2 2h-2"/><path d="M7 21H5a2 2 0 0 1-2-2v-2"/><path d="M7 8h8"/><path d="M7 12h10"/><path d="M7 16h6"/>',
  close: '<path d="M18 6 6 18"/><path d="m6 6 12 12"/>',
};
const isMac = /Mac/.test(navigator.userAgent);
const MOD = isMac ? '⌘' : 'Ctrl+';
const ALT = isMac ? '⌥' : 'Alt+';

type PanelDom = HTMLElement & { rtFind?: FindPanel };

function el<K extends keyof HTMLElementTagNameMap>(tag: K, cls: string, attrs: Record<string, string> = {}): HTMLElementTagNameMap[K] {
  const e = document.createElement(tag);
  e.className = cls;
  for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, v);
  return e;
}

class FindPanel implements Panel {
  dom: HTMLElement;
  top = true;
  private findInput: HTMLInputElement;
  private replaceInput: HTMLInputElement;
  private count: HTMLElement;
  private toggles: Record<'caseSensitive' | 'wholeWord' | 'regexp', HTMLButtonElement>;
  private scopeButton: HTMLButtonElement;
  private expandButton: HTMLButtonElement;
  private replaceOpen: boolean;
  /** Where find-as-you-type starts looking: the cursor when the search began. */
  private typingFrom: number;
  private onResize = () => this.place();

  constructor(
    private view: EditorView,
    private host: FindHost,
  ) {
    this.replaceOpen = host.options()?.replaceOpen ?? false;
    this.typingFrom = view.state.selection.main.from;
    this.dom = el('div', 'rt-find', { role: 'search', 'aria-label': 'Find and replace' });
    (this.dom as PanelDom).rtFind = this;

    this.expandButton = this.button('expand', 'Toggle Replace', () => this.setReplaceOpen(!this.replaceOpen), 'rt-find-expand');

    this.findInput = el('input', 'rt-find-input', { type: 'text', placeholder: 'Find', 'aria-label': 'Find', 'main-field': 'true', spellcheck: 'false' });
    const toggle = (label: string, title: string, key: 'caseSensitive' | 'wholeWord' | 'regexp') => {
      const b = el('button', `rt-find-option rt-find-${key}`, { title, 'aria-label': title, 'aria-pressed': 'false', tabindex: '-1' });
      b.textContent = label;
      b.addEventListener('mousedown', (e) => e.preventDefault());
      b.addEventListener('click', () => this.flip(key));
      return b;
    };
    this.toggles = {
      caseSensitive: toggle('Aa', `Match Case (${ALT}C)`, 'caseSensitive'),
      wholeWord: toggle('ab', `Match Whole Word (${ALT}W)`, 'wholeWord'),
      regexp: toggle('.*', `Use Regular Expression (${ALT}R)`, 'regexp'),
    };
    const findBox = el('div', 'rt-find-box');
    findBox.append(this.findInput, this.toggles.caseSensitive, this.toggles.wholeWord, this.toggles.regexp);

    this.count = el('span', 'rt-find-count', { 'aria-live': 'polite' });
    const prev = this.button('up', `Previous Match (⇧Enter, ${isMac ? '⇧⌘G' : '⇧F3'})`, () => this.go('previous'));
    const next = this.button('down', `Next Match (Enter, ${isMac ? '⌘G' : 'F3'})`, () => this.go('next'));
    this.scopeButton = this.button('scope', `Find in Selection (${ALT}L)`, () => this.toggleScope(), 'rt-find-scope-button');
    const close = this.button('close', 'Close (Escape)', () => closeSearchPanel(this.view));
    const findRow = el('div', 'rt-find-row');
    findRow.append(findBox, this.count, prev, next, this.scopeButton, close);

    this.replaceInput = el('input', 'rt-find-input', { type: 'text', placeholder: 'Replace', 'aria-label': 'Replace', spellcheck: 'false' });
    const replaceBox = el('div', 'rt-find-box');
    replaceBox.append(this.replaceInput);
    const one = el('button', 'rt-find-text-button', { title: 'Replace (Enter)', tabindex: '-1' });
    one.textContent = 'Replace';
    one.addEventListener('click', () => this.replace(false));
    const all = el('button', 'rt-find-text-button', { title: `Replace All (${MOD}Enter)`, tabindex: '-1' });
    all.textContent = 'All';
    all.addEventListener('click', () => this.replace(true));
    const replaceRow = el('div', 'rt-find-row rt-find-replace-row');
    replaceRow.append(replaceBox, one, all);

    const rows = el('div', 'rt-find-rows');
    rows.append(findRow, replaceRow);
    this.dom.append(this.expandButton, rows);

    this.findInput.addEventListener('input', () => this.commit(true));
    this.replaceInput.addEventListener('input', () => this.commit(false));
    this.dom.addEventListener('keydown', (e) => this.keydown(e));
    this.sync();
    this.setReplaceOpen(this.replaceOpen);
  }

  mount(): void {
    this.place();
    window.addEventListener('resize', this.onResize);
  }

  destroy(): void {
    window.removeEventListener('resize', this.onResize);
    // Closing ends find-in-selection. Not mid-update: the panel is destroyed inside one.
    const view = this.view;
    queueMicrotask(() => view.state.field(scopeField, false) && view.dispatch({ effects: setScope.of(null) }));
  }

  update(u: ViewUpdate): void {
    const queryChanged = u.transactions.some((tr) => tr.effects.some((e) => e.is(setSearchQuery)));
    if (queryChanged) this.sync();
    if (queryChanged || u.docChanged || u.selectionSet || u.transactions.some((tr) => tr.effects.some((e) => e.is(setScope)))) this.showCount();
    if (u.geometryChanged) this.place();
  }

  /** Opens (or re-focuses) the widget for Cmd+F / Cmd+Opt+F. */
  focus(replace: boolean): void {
    if (replace) this.setReplaceOpen(true);
    const target = replace && this.findInput.value ? this.replaceInput : this.findInput;
    target.focus();
    target.select();
  }

  private button(icon: keyof typeof ICON, title: string, run: () => void, cls = ''): HTMLButtonElement {
    const b = el('button', `rt-find-button ${cls}`.trim(), { title, 'aria-label': title, tabindex: '-1' });
    b.innerHTML = svg(ICON[icon]);
    b.addEventListener('mousedown', (e) => e.preventDefault()); // keep focus in the input
    b.addEventListener('click', run);
    return b;
  }

  private place(): void {
    this.dom.style.top = `${Math.round(this.host.top()) + 6}px`;
  }

  private spec() {
    return getSearchQuery(this.view.state);
  }

  /** Shows the state's query in the inputs and toggles (it can change from outside, e.g. Cmd+F). */
  private sync(): void {
    const q = this.spec();
    if (this.findInput.value !== q.search) this.findInput.value = q.search;
    if (this.replaceInput.value !== q.replace) this.replaceInput.value = q.replace;
    for (const key of ['caseSensitive', 'wholeWord', 'regexp'] as const) {
      this.toggles[key].classList.toggle('is-active', q[key]);
      this.toggles[key].setAttribute('aria-pressed', String(q[key]));
    }
    const scoped = !!this.view.state.field(scopeField, false);
    this.scopeButton.classList.toggle('is-active', scoped);
    this.showCount();
  }

  private showCount(): void {
    const q = this.spec();
    const bad = problem(q);
    this.findInput.classList.toggle('is-invalid', !!bad);
    if (bad !== null) {
      this.count.textContent = bad || 'No results';
      this.count.classList.toggle('is-empty', true);
      return;
    }
    const { total, current } = tally(this.view.state, q);
    const plus = total >= MAX_COUNT ? '+' : '';
    this.count.textContent = total ? `${current || '?'} of ${total}${plus}` : 'No results';
    this.count.classList.toggle('is-empty', !total);
  }

  private query(patch: Partial<{ search: string; replace: string; caseSensitive: boolean; wholeWord: boolean; regexp: boolean }> = {}): SearchQuery {
    const q = this.spec();
    return new SearchQuery({
      search: patch.search ?? this.findInput.value,
      replace: patch.replace ?? this.replaceInput.value,
      caseSensitive: patch.caseSensitive ?? q.caseSensitive,
      wholeWord: patch.wholeWord ?? q.wholeWord,
      regexp: patch.regexp ?? q.regexp,
      test: this.view.state.field(scopeField, false) ? inScope : undefined,
    });
  }

  /** Puts the inputs' query into the editor. Typing in Find also jumps to the first match. */
  private commit(jump: boolean, patch: Parameters<FindPanel['query']>[0] = {}): void {
    const query = this.query(patch);
    if (query.eq(this.spec())) return;
    const effects: StateEffect<unknown>[] = [setSearchQuery.of(query)];
    const match = jump ? firstMatchFrom(this.view.state, query, this.typingFrom) : null;
    if (match) effects.push(EditorView.scrollIntoView(match.from, { y: 'nearest', yMargin: 48 }));
    this.view.dispatch({ effects, ...(match ? { selection: { anchor: match.from, head: match.to }, userEvent: 'select.search' } : {}) });
    this.save();
  }

  private flip(key: 'caseSensitive' | 'wholeWord' | 'regexp'): void {
    this.commit(true, { [key]: !this.spec()[key] });
  }

  private toggleScope(): void {
    const sel = this.view.state.selection.main;
    const on = !this.view.state.field(scopeField, false) && !sel.empty;
    this.view.dispatch({ effects: setScope.of(on ? { from: sel.from, to: sel.to } : null) });
    this.typingFrom = on ? sel.from : this.typingFrom;
    // A fresh query object, so the highlighter and counter pick up the new range.
    this.view.dispatch({ effects: setSearchQuery.of(this.query()) });
    this.sync();
  }

  private setReplaceOpen(open: boolean): void {
    this.replaceOpen = open;
    this.dom.classList.toggle('is-replacing', open);
    this.expandButton.setAttribute('aria-expanded', String(open));
    this.save();
  }

  go(direction: 'next' | 'previous'): void {
    this.commit(false);
    (direction === 'next' ? findNext : findPrevious)(this.view);
    this.typingFrom = this.view.state.selection.main.from;
  }

  private replace(all: boolean): void {
    this.commit(false);
    if (all) replaceAll(this.view);
    else replaceNext(this.view);
    this.typingFrom = this.view.state.selection.main.from;
  }

  private save(): void {
    const q = this.spec();
    this.host.saveOptions({ caseSensitive: q.caseSensitive, wholeWord: q.wholeWord, regexp: q.regexp, replaceOpen: this.replaceOpen });
  }

  private keydown(e: KeyboardEvent): void {
    const mod = isMac ? e.metaKey : e.ctrlKey;
    const inReplace = e.target === this.replaceInput;
    let handled = true;
    if (e.key === 'Escape') closeSearchPanel(this.view);
    else if (e.key === 'Enter' && inReplace) this.replace(mod);
    else if (e.key === 'Enter') this.go(e.shiftKey ? 'previous' : 'next');
    else if (e.altKey && !mod && e.code === 'KeyC') this.flip('caseSensitive');
    else if (e.altKey && !mod && e.code === 'KeyW') this.flip('wholeWord');
    else if (e.altKey && !mod && e.code === 'KeyR') this.flip('regexp');
    else if (e.altKey && !mod && e.code === 'KeyL') this.toggleScope();
    else handled = false;
    if (handled) {
      e.preventDefault();
      e.stopPropagation();
    }
  }
}

// ---- Wiring --------------------------------------------------------------------------------------
export function find(host: FindHost): Extension {
  const saved = host.options() ?? {};
  return [
    scopeField,
    search({
      top: true,
      caseSensitive: saved.caseSensitive ?? false,
      wholeWord: saved.wholeWord ?? false,
      regexp: saved.regexp ?? false,
      literal: true,
      createPanel: (view) => new FindPanel(view, host),
      scrollToMatch: (range) => EditorView.scrollIntoView(range, { y: 'nearest', yMargin: 48 }),
    }),
    // Keep the cursor and matches out from under the pinned header (and the widget when it's open).
    EditorView.scrollMargins.of((view) => ({
      top: host.top() + (searchPanelOpen(view.state) ? (document.querySelector('.rt-find') as HTMLElement | null)?.offsetHeight ?? 0 : 0),
    })),
  ];
}

function panelOf(view: EditorView): FindPanel | null {
  return (view.dom.querySelector('.rt-find') as PanelDom | null)?.rtFind ?? null;
}

/** Cmd+F, Cmd+Opt+F, Cmd+G and ⇧Cmd+G, sent by the extension host (or the ⋯ menu). */
export function runFind(view: EditorView, action: FindAction): void {
  const open = searchPanelOpen(view.state);
  if ((action === 'next' || action === 'previous') && open && getSearchQuery(view.state).valid) {
    (action === 'next' ? findNext : findPrevious)(view);
    return;
  }
  const focused = document.activeElement?.closest('.rt-find');
  const previous = getSearchQuery(view.state);
  if (!open) openSearchPanel(view);
  // Seed from the selection ourselves: CodeMirror's own seeding drops find-in-selection.
  if (!focused) {
    const scoped = !!view.state.field(scopeField, false);
    const query = new SearchQuery({
      search: seedText(view.state, previous.search),
      replace: previous.replace,
      caseSensitive: previous.caseSensitive,
      wholeWord: previous.wholeWord,
      regexp: previous.regexp,
      test: scoped ? inScope : undefined,
    });
    view.dispatch({ effects: setSearchQuery.of(query) });
  }
  const panel = panelOf(view);
  if (!panel) return;
  if (action === 'next' || action === 'previous') panel.go(action);
  else panel.focus(action === 'replace');
}
