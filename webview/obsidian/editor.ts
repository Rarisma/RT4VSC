// The Obsidian editor webview (Live Preview). Text edits go to the extension host, which applies
// them to the real TextDocument, so saving, undo, dirty state and other editors all behave as they
// do for any VS Code file.
import { ChangeSet, Compartment, EditorState, Text, Transaction } from '@codemirror/state';
import { EditorView, drawSelection, dropCursor, keymap, lineNumbers } from '@codemirror/view';
import { defaultKeymap, indentWithTab } from '@codemirror/commands';
import { LanguageDescription, LanguageSupport, StreamLanguage, forceParsing, indentUnit, syntaxHighlighting } from '@codemirror/language';
import { commonmarkLanguage, markdown } from '@codemirror/lang-markdown';
import { GFM } from '@lezer/markdown';
import { classHighlighter } from '@lezer/highlight';
import { python } from '@codemirror/lang-python';
import { javascript } from '@codemirror/lang-javascript';
import { json } from '@codemirror/lang-json';
import { yaml } from '@codemirror/lang-yaml';
import { shell } from '@codemirror/legacy-modes/mode/shell';
import { LivePreviewHost, Part, livePreview, refresh } from './livePreview';
import { InsertKind, insert } from './insert';
import { proseWords, spellcheck } from './spell';
import { obsidianSyntax } from './syntax';
import { Unconfirmed, hashText, recover } from './drafts';
import { folding, restoreFolds } from './folding';
import { mathEditing } from './math';
import addonFor from 'rt4vsc-private/webview';
import { AutocorrectConfig, autocorrect, doubleSpaces } from './autocorrect';
import { ribbon } from './ribbon';
import { listIndent, listOutdent } from './lists';
import { FindAction, FindOptions, find, runFind } from './find';
import { tableKeys, tableMenu } from './tables';
import { cellMenu, clickCell, finishActiveCell } from './tableEditor';
import { Analysis, analyse, countWords, sectionAt } from '../../src/obsidian/wordcount';

interface Bridge {
  post(msg: unknown): void;
  decorate(root: HTMLElement): void;
  getState(): Record<string, unknown>;
  setState(patch: Record<string, unknown>): void;
}
declare global {
  interface Window {
    RT: Bridge;
  }
}

const rt = window.RT;
const post = rt.post;
const body = document.body;
const header = document.querySelector('.view-header') as HTMLElement;
const host = document.getElementById('editor') as HTMLElement;
const isMac = navigator.platform.toUpperCase().includes('MAC');

// ---- Rendered parts and link answers from the extension host -------------------------------------
const htmlCache = new Map<string, string>();
const linkCache = new Map<string, string | null>();
const inflight = new Set<string>();
let requestQueued = false;
const wantedParts = new Map<string, Part>();
const wantedLinks = new Set<string>();

const lpHost: LivePreviewHost = {
  html: (key) => htmlCache.get(key),
  link: (path) => linkCache.get(path),
  request(parts, links) {
    for (const p of parts) if (!inflight.has(p.key)) wantedParts.set(p.key, p);
    for (const l of links) if (!inflight.has(`link:${l}`)) wantedLinks.add(l);
    if (requestQueued || (!wantedParts.size && !wantedLinks.size)) return;
    requestQueued = true;
    queueMicrotask(() => {
      requestQueued = false;
      const ps = [...wantedParts.values()];
      const ls = [...wantedLinks];
      wantedParts.clear();
      wantedLinks.clear();
      ps.forEach((p) => inflight.add(p.key));
      ls.forEach((l) => inflight.add(`link:${l}`));
      if (ps.length || ls.length) post({ type: 'need', parts: ps, links: ls });
    });
  },
  decorate: (el) => rt.decorate(el),
  activate(el, newTab) {
    const kind = el.dataset.lpKind;
    if (kind === 'wiki') {
      post({ type: 'open', file: el.dataset.file, href: el.dataset.href, sub: el.dataset.sub, newTab });
    } else if (kind === 'internal') {
      const href = el.dataset.lpHref ?? '';
      let decoded = href;
      try {
        decoded = decodeURI(href);
      } catch {
        /* keep raw */
      }
      const [p, ...rest] = decoded.split('#');
      post({ type: 'open', href: decoded, sub: rest.join('#') || undefined, path: p, newTab });
    } else if (kind === 'external') {
      post({ type: 'external', href: el.dataset.lpHref });
    } else if (kind === 'tag') {
      post({ type: 'tag', tag: el.dataset.tag });
    }
  },
  tableCell: (v, widget, cell) => clickCell(v, lpHost, widget, cell),
  tableMenu: (v, widget, cell, x, y) => cellMenu(v, lpHost, widget, cell, x, y),
};

// ---- Spell checking (Hunspell in the extension host) ---------------------------------------------
let suggestId = 0;
const suggestWaiters = new Map<number, (s: string[]) => void>();
const spell = spellcheck({
  check: (words) => post({ type: 'spellCheck', words }),
  suggest: (word) =>
    new Promise((resolve) => {
      const id = ++suggestId;
      suggestWaiters.set(id, resolve);
      post({ type: 'spellSuggest', id, word });
    }),
  addWord: (word) => post({ type: 'spellAdd', word }),
});

/** Long notes are parsed as you scroll. Edits to the whole note need all of it, to tell prose from code. */
const parseWholeNote = () => forceParsing(view, view.state.doc.length, 5000);

// ---- Fix all spelling: the host checks every word, the user picks, the fixes come back here ----------
function allWords() {
  parseWholeNote();
  return proseWords(view.state, 0, view.state.doc.length).filter((w) => !spell.isIgnored(w.word));
}
/** Replaces every occurrence of each word (as checked: ’ reads as ') in one undoable edit. */
function replaceWords(fixes: Record<string, string>): number {
  const changes = allWords()
    .filter((w) => Object.prototype.hasOwnProperty.call(fixes, w.word))
    .map((w) => ({ from: w.from, to: w.to, insert: fixes[w.word] }));
  if (changes.length) view.dispatch({ changes, userEvent: 'input.spellfix', scrollIntoView: false });
  return changes.length;
}

// ---- The private add-on, in builds that have one (see src/obsidian/addon.ts) --------------------
const addon = addonFor?.({
  post,
  addWord: (word) => post({ type: 'spellAdd', word }),
  getState: () => rt.getState(),
  setState: (patch) => rt.setState(patch),
});

// ---- Settings that change the editor itself -------------------------------------------------------
const gutterNumbers = new Compartment();
let showingNumbers = false;
let autocorrectConfig: AutocorrectConfig = { enabled: false, doubleSpaces: false, words: {} };
function applyEditorSettings(s: { lineNumbers?: boolean; ribbon?: boolean; autocorrect?: AutocorrectConfig } | undefined): void {
  if (s?.autocorrect) autocorrectConfig = s.autocorrect;
  body.classList.toggle('has-ribbon', s?.ribbon !== false);
  const want = !!s?.lineNumbers;
  body.classList.toggle('has-line-numbers', want);
  if (want === showingNumbers) return;
  showingNumbers = want;
  view.dispatch({ effects: gutterNumbers.reconfigure(want ? lineNumbers() : []) });
}

// ---- The editing ribbon (formatting tools in the header row) -------------------------------------------------
const toolbar = ribbon(header, () => view, { command: (id) => post({ type: 'command', id }) });

// ---- Word counts (shown in VS Code's status bar) --------------------------------------------------
let counted: { doc: Text; analysis: Analysis } | undefined;
let countTimer: number | undefined;
function sendCounts(): void {
  const state = view.state;
  if (counted?.doc !== state.doc) counted = { doc: state.doc, analysis: analyse(state.doc.toString()) };
  const a = counted.analysis;
  const sec = sectionAt(a, state.selection.main.head);
  const ranges = state.selection.ranges.filter((r) => !r.empty);
  post({
    type: 'counts',
    words: a.words,
    chars: a.chars,
    section: sec ? { title: sec.title, words: sec.words } : null,
    selection: ranges.length ? ranges.reduce((n, r) => n + countWords(state.sliceDoc(r.from, r.to)), 0) : null,
  });
}
const counts = EditorView.updateListener.of((u) => {
  if (!u.docChanged && !u.selectionSet) return;
  clearTimeout(countTimer);
  countTimer = window.setTimeout(sendCounts, u.docChanged ? 300 : 120);
});

// ---- Fenced code languages (bundled; the webview can't load modules lazily) -------------------
const codeLanguages = [
  LanguageDescription.of({ name: 'python', alias: ['py', 'python3'], support: python() }),
  LanguageDescription.of({ name: 'javascript', alias: ['js', 'jsx', 'node'], support: javascript({ jsx: true }) }),
  LanguageDescription.of({ name: 'typescript', alias: ['ts', 'tsx'], support: javascript({ typescript: true, jsx: true }) }),
  LanguageDescription.of({ name: 'json', alias: ['jsonc', 'json5'], support: json() }),
  LanguageDescription.of({ name: 'yaml', alias: ['yml'], support: yaml() }),
  LanguageDescription.of({ name: 'shell', alias: ['sh', 'bash', 'zsh', 'console', 'shellscript'], support: new LanguageSupport(StreamLanguage.define(shell)) }),
];

// ---- Sync with the TextDocument ----------------------------------------------------------------
/** The document as the extension host last knew it; `pending` are local edits since then. */
let base: Text = Text.empty;
let pending: ChangeSet | null = null;
let flushTimer: number | undefined;
/** Edits sent to the host that it hasn't confirmed applying yet. */
const unconfirmed = new Unconfirmed<Text>();
/** The last text the host confirmed holding, and its hash (the base a draft is restored onto). */
let confirmed: Text = Text.empty;
let confirmedHash = hashText('');
let draftTimer: number | undefined;
/** Set when the host reports an edit it couldn't apply. */
let applyError: string | undefined;

function setConfirmed(t: Text): void {
  confirmed = t;
  confirmedHash = hashText(t.toString());
}

/** Keeps a copy of the text in webview state while any of it is unconfirmed (see drafts.ts). */
function writeDraft(): void {
  clearTimeout(draftTimer);
  const dirty = (pending && !pending.empty) || unconfirmed.size > 0 || applyError !== undefined;
  if (dirty && view.state.doc.eq(confirmed) && !applyError) {
    rt.setState({ draft: undefined });
  } else if (dirty) {
    rt.setState({ draft: { text: view.state.doc.toString(), base: confirmedHash, at: Date.now() } });
  } else {
    rt.setState({ draft: undefined });
  }
}

function scheduleDraft(): void {
  clearTimeout(draftTimer);
  draftTimer = window.setTimeout(writeDraft, 200);
}

function flush(): void {
  clearTimeout(flushTimer);
  if (!pending || pending.empty) {
    pending = null;
    return;
  }
  const changes: { fromLine: number; fromCh: number; toLine: number; toCh: number; from: number; to: number; insert: string }[] = [];
  pending.iterChanges((fromA, toA, _fromB, _toB, inserted) => {
    const a = base.lineAt(fromA);
    const b = base.lineAt(toA);
    changes.push({
      from: fromA,
      to: toA,
      fromLine: a.number - 1,
      fromCh: fromA - a.from,
      toLine: b.number - 1,
      toCh: toA - b.from,
      insert: inserted.toString(),
    });
  });
  base = view.state.doc;
  pending = null;
  const seq = unconfirmed.add(view.state.doc, Date.now());
  post({ type: 'change', seq, changes });
  scheduleDraft();
}

const syncOut = EditorView.updateListener.of((u) => {
  if (!u.docChanged) return;
  if (u.transactions.some((tr) => tr.annotation(Transaction.remote))) return;
  pending = pending ? pending.compose(u.changes) : u.changes;
  clearTimeout(flushTimer);
  flushTimer = window.setTimeout(flush, 300);
  scheduleDraft();
});

/** The smallest single replacement that turns `cur` into `next`. */
function diff(cur: string, next: string): { from: number; to: number; insert: string } {
  let start = 0;
  const max = Math.min(cur.length, next.length);
  while (start < max && cur.charCodeAt(start) === next.charCodeAt(start)) start++;
  let endCur = cur.length;
  let endNew = next.length;
  while (endCur > start && endNew > start && cur.charCodeAt(endCur - 1) === next.charCodeAt(endNew - 1)) {
    endCur--;
    endNew--;
  }
  return { from: start, to: endCur, insert: next.slice(start, endNew) };
}

/** Replaces the text with the host's version, touching only the part that differs. */
function setText(text: string): void {
  const cur = view.state.doc.toString();
  pending = null;
  clearTimeout(flushTimer);
  if (cur !== text) {
    view.dispatch({
      changes: diff(cur, text),
      annotations: [Transaction.remote.of(true), Transaction.addToHistory.of(false)],
    });
  }
  base = view.state.doc;
  // The host's text is authoritative: anything still in flight was made against an older version.
  unconfirmed.clear();
  applyError = undefined;
  setConfirmed(view.state.doc);
  updateBanner();
  writeDraft();
}

// ---- "Not saved" banner -------------------------------------------------------------------------
/** How long an edit may go unconfirmed before the view warns that it isn't being saved. */
const STALE_MS = 5000;
const banner = document.createElement('div');
banner.className = 'rt-save-banner';
banner.setAttribute('role', 'alert');
banner.hidden = true;
document.body.appendChild(banner);
let noticeTimer: number | undefined;

function updateBanner(): void {
  if (applyError !== undefined) {
    banner.className = 'rt-save-banner is-error';
    banner.textContent = `Not saved: VS Code couldn't apply your last edit (${applyError}). Your text is kept in this tab; copy it somewhere safe before closing it.`;
    banner.hidden = false;
  } else if (unconfirmed.oldestAge(Date.now()) > STALE_MS) {
    banner.className = 'rt-save-banner is-error';
    banner.textContent =
      "Not saved: lost contact with VS Code (the remote connection may have dropped). Keep typing if you like; your text is kept in this tab and is restored when the window reloads. Don't close this tab until it's saved.";
    banner.hidden = false;
  } else if (banner.classList.contains('is-error')) {
    banner.hidden = true;
    banner.className = 'rt-save-banner';
  }
}

function notice(text: string): void {
  clearTimeout(noticeTimer);
  banner.className = 'rt-save-banner is-notice';
  banner.textContent = text;
  banner.hidden = false;
  noticeTimer = window.setTimeout(() => {
    if (banner.classList.contains('is-notice')) banner.hidden = true;
  }, 8000);
}

window.setInterval(updateBanner, 1000);

// ---- The editor -----------------------------------------------------------------------------------
const view = new EditorView({
  parent: host,
  state: EditorState.create({
    doc: '',
    extensions: [
      markdown({
        base: commonmarkLanguage,
        extensions: [GFM, obsidianSyntax],
        codeLanguages,
        completeHTMLTags: false,
      }),
      syntaxHighlighting(classHighlighter),
      livePreview(lpHost),
      gutterNumbers.of([]),
      toolbar,
      spell.extension,
      addon?.extension ?? [],
      folding((lines) => post({ type: 'folds', lines })),
      EditorView.lineWrapping,
      drawSelection(),
      dropCursor(),
      indentUnit.of('\t'),
      EditorState.tabSize.of(4),
      mathEditing(),
      autocorrect(() => autocorrectConfig),
      tableKeys,
      tableMenu,
      find({
        top: () => headerBottom(),
        options: () => rt.getState().find as Partial<FindOptions> | undefined,
        saveOptions: (o) => rt.setState({ find: o }),
      }),
      keymap.of([
        { key: 'Mod-b', run: (v) => insert(v, 'bold') },
        { key: 'Mod-i', run: (v) => insert(v, 'italic') },
        // List items indent the Obsidian way; anything else gets plain indentation.
        { key: 'Tab', run: listIndent, shift: listOutdent },
        indentWithTab,
        ...defaultKeymap,
      ]),
      // Chromium's checker is off in VS Code webviews; ours (above) replaces it.
      EditorView.contentAttributes.of({ spellcheck: 'false', autocorrect: 'on', autocapitalize: 'on' }),
      syncOut,
      counts,
      EditorView.domEventHandlers({
        blur: () => {
          flush();
          return false;
        },
      }),
    ],
  }),
});

// Keys VS Code would otherwise take: bold/italic (sidebar, …), and undo/redo/save, which must run
// after our pending edits have reached the document.
window.addEventListener(
  'keydown',
  (e) => {
    const mod = isMac ? e.metaKey : e.ctrlKey;
    if (!mod || e.altKey) return;
    const k = e.key.toLowerCase();
    if ((k === 'b' || k === 'i') && !e.shiftKey && view.hasFocus) {
      e.stopImmediatePropagation();
      return; // CodeMirror's keymap on the content element handles it
    }
    // Undo/redo inside a text box (the find widget) undoes the typing there, not the note.
    if ((k === 'z' || k === 'y') && (e.target as HTMLElement | null)?.closest?.('input, textarea')) {
      e.stopImmediatePropagation();
      return;
    }
    if (k === 'z' || k === 'y' || k === 's') {
      if (k === 's') finishActiveCell(); // a table cell being edited is part of what's saved
      flush();
      e.preventDefault();
      e.stopImmediatePropagation();
      post({ type: k === 's' ? 'save' : k === 'y' || e.shiftKey ? 'redo' : 'undo' });
    }
  },
  true,
);
// Stop bold/italic keys bubbling out of the editor to VS Code after CodeMirror handled them.
view.contentDOM.addEventListener('keydown', (e) => {
  const mod = isMac ? e.metaKey : e.ctrlKey;
  const k = e.key.toLowerCase();
  if (mod && !e.altKey && !e.shiftKey && (k === 'b' || k === 'i')) e.stopPropagation();
  // Fold / unfold (all): CodeMirror's fold keymap handled these; VS Code has the same chords.
  if (e.defaultPrevented && (e.code === 'BracketLeft' || e.code === 'BracketRight')) e.stopPropagation();
});

// ---- Scrolling ----------------------------------------------------------------------------------
/** The bottom of what's pinned at the top: the header, and the ribbon when it's showing. */
function headerBottom(): number {
  const bar = document.querySelector('.rt-ribbon') as HTMLElement | null;
  return Math.max(header.getBoundingClientRect().bottom, bar && bar.offsetParent ? bar.getBoundingClientRect().bottom : 0);
}

function topLine(): number {
  if (window.scrollY < 8) return 0;
  const block = view.lineBlockAtHeight(headerBottom() + 4 - view.documentTop);
  return view.state.doc.lineAt(block.from).number - 1;
}

/** Scrolls a source line to the top and puts the cursor there (search results, #heading links). */
function scrollToLine(line: number): void {
  const doc = view.state.doc;
  const n = Math.max(1, Math.min(doc.lines, line + 1));
  const pos = doc.line(n).from;
  view.dispatch({ selection: { anchor: pos } });
  requestAnimationFrame(() => {
    if (line <= 0) return window.scrollTo(0, 0);
    view.requestMeasure({
      read: () => view.lineBlockAt(pos).top + view.documentTop,
      write: (top) => window.scrollTo(0, window.scrollY + top - headerBottom() - 8),
    });
  });
}

let scrollTimer: number | undefined;
window.addEventListener('scroll', () => {
  clearTimeout(scrollTimer);
  scrollTimer = window.setTimeout(() => {
    const line = topLine();
    rt.setState({ line });
    post({ type: 'topLine', line });
  }, 150);
});

// ---- Messages from the extension host ------------------------------------------------------------
window.addEventListener('message', (event) => {
  const msg = event.data;
  if (typeof msg?.type === 'string' && msg.type.startsWith('addon:')) {
    addon?.onMessage(view, msg);
    return;
  }
  switch (msg.type) {
    case 'insert':
      insert(view, msg.kind as InsertKind);
      return;
    case 'find':
      runFind(view, msg.action as FindAction);
      return;
    case 'spellAnswer':
      spell.answer(view, msg.bad, msg.ok);
      return;
    case 'spellSuggestions':
      suggestWaiters.get(msg.id)?.(msg.suggestions);
      suggestWaiters.delete(msg.id);
      return;
    case 'spellReset':
      spell.reset(view, msg.enabled);
      return;
    case 'spellAll': {
      const counts: Record<string, number> = {};
      for (const w of allWords()) counts[w.word] = (counts[w.word] ?? 0) + 1;
      post({ type: 'spellAllWords', counts });
      return;
    }
    case 'spellReplace': {
      const n = replaceWords(msg.fixes as Record<string, string>);
      notice(`Fixed ${n} misspelling${n === 1 ? '' : 's'}. Cmd/Ctrl+Z undoes them all.`);
      return;
    }
    case 'removeDoubleSpaces': {
      parseWholeNote();
      const sel = view.state.selection.main;
      const ranges = sel.empty ? doubleSpaces(view.state) : doubleSpaces(view.state, sel.from, sel.to);
      if (ranges.length) view.dispatch({ changes: ranges, userEvent: 'delete.spaces' });
      notice(ranges.length ? `Removed ${ranges.length} double space${ranges.length === 1 ? '' : 's'}.` : 'No double spaces found.');
      return;
    }
    case 'ack': {
      if (msg.ok === false) {
        applyError = String(msg.error ?? 'unknown error');
      } else {
        const after = unconfirmed.confirm(msg.seq);
        if (after) setConfirmed(after);
      }
      updateBanner();
      writeDraft();
      return;
    }
    case 'init': {
      document.getElementById('edit-title')!.textContent = msg.title;
      applyEditorSettings(msg.settings);
      const draft = rt.getState().draft;
      setText(msg.text);
      const rec = recover(draft, msg.text);
      const when = typeof (draft as { at?: number })?.at === 'number' ? new Date((draft as { at: number }).at).toLocaleTimeString() : '';
      if (rec.kind === 'restore') {
        // A normal (local) edit, so it flows to the document like typing and gets saved.
        view.dispatch({ changes: diff(view.state.doc.toString(), rec.text), userEvent: 'input' });
        flush();
        notice(`Restored edits that hadn't been saved${when ? ` (last typed at ${when})` : ''}.`);
      } else if (rec.kind === 'conflict') {
        post({ type: 'recovered', text: rec.text, at: (draft as { at: number }).at });
        rt.setState({ draft: undefined });
      }
      if (Array.isArray(msg.folds) && msg.folds.length) restoreFolds(view, msg.folds);
      sendCounts();
      const saved = rt.getState().line;
      if (typeof msg.scroll === 'number') scrollToLine(msg.scroll);
      else if (typeof saved === 'number' && saved > 0) scrollToLine(saved);
      if (msg.focus !== false) view.focus();
      return;
    }
    case 'text':
      setText(msg.text);
      return;
    case 'have': {
      for (const [k, v] of Object.entries(msg.html as Record<string, string>)) {
        htmlCache.set(k, v);
        inflight.delete(k);
      }
      for (const [k, v] of Object.entries(msg.links as Record<string, string | null>)) {
        linkCache.set(k, v);
        inflight.delete(`link:${k}`);
      }
      view.dispatch({ effects: refresh.of(null) });
      return;
    }
    case 'invalidate':
      if (msg.parts) htmlCache.clear();
      if (msg.links) linkCache.clear();
      inflight.clear();
      view.dispatch({ effects: refresh.of(null) });
      return;
    case 'scrollTo':
      scrollToLine(msg.line);
      return;
    case 'title':
      document.getElementById('edit-title')!.textContent = msg.title;
      return;
    case 'settings':
      applyEditorSettings(msg.settings);
      return;
  }
});

post({ type: 'ready' });
