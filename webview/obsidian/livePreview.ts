// Live Preview: Obsidian's editing view. The markdown stays editable text, but syntax is hidden
// and formatting shown everywhere except where the cursor is. Blocks Obsidian renders as widgets
// (callouts, tables, math, embeds, properties, mermaid) are rendered by the extension host with
// the same renderer as reading view, and swapped back to source when the cursor enters them.
import { EditorState, Extension, Range, StateEffect, StateField } from '@codemirror/state';
import { Decoration, DecorationSet, EditorView, WidgetType } from '@codemirror/view';
import { ensureSyntaxTree, syntaxTree } from '@codemirror/language';
import type { SyntaxNode } from '@lezer/common';
import { parseWikiTarget } from './syntax';

export interface Part {
  key: string;
  src: string;
  inline: boolean;
}

export interface LivePreviewHost {
  /** Rendered HTML for a part, or undefined when it hasn't been rendered yet. */
  html(key: string): string | undefined;
  /** The file a link path resolves to; null when unresolved; undefined when not known yet. */
  link(path: string): string | null | undefined;
  /** Ask the extension host to render parts / resolve links; answers arrive via `refresh`. */
  request(parts: Part[], links: string[]): void;
  /** Post-processing for widget HTML (mermaid, copy buttons). */
  decorate(el: HTMLElement): void;
  /** A rendered link or tag was clicked. */
  activate(el: HTMLElement, newTab: boolean): void;
  /** A cell of a rendered table was clicked; true when it opened for editing. */
  tableCell?(view: EditorView, widget: HTMLElement, cell: HTMLTableCellElement): boolean;
  /** A cell of a rendered table was right-clicked; true when a menu opened. */
  tableMenu?(view: EditorView, widget: HTMLElement, cell: HTMLTableCellElement, x: number, y: number): boolean;
}

/** Dispatch this after new HTML or link answers arrive so the decorations rebuild. */
export const refresh = StateEffect.define<null>();

/** Whether the editor has focus. Unfocused, nothing is revealed: the note reads as rendered. */
const setFocused = StateEffect.define<boolean>();
const focused = StateField.define<boolean>({
  create: () => false,
  update: (v, tr) => tr.effects.reduce((acc, e) => (e.is(setFocused) ? e.value : acc), v),
});

const SCHEME = /^[a-z][a-z0-9+.-]*:/i;
const HIDE = Decoration.replace({});

class HtmlWidget extends WidgetType {
  constructor(
    readonly html: string,
    readonly block: boolean,
    readonly kind: string,
    readonly host: LivePreviewHost,
  ) {
    super();
  }
  eq(other: HtmlWidget): boolean {
    return other.html === this.html && other.block === this.block && other.kind === this.kind;
  }
  toDOM(view: EditorView): HTMLElement {
    const el = document.createElement(this.block ? 'div' : 'span');
    el.className = `lp-widget lp-widget-${this.kind} markdown-rendered` + (this.block ? ' lp-block-widget' : '');
    el.innerHTML = this.html;
    this.host.decorate(el);
    el.addEventListener('mousedown', (e) => {
      const t = e.target as HTMLElement;
      // Let interactive bits work; links are handled by the document-level click handler.
      if (t.closest('a, summary, input, textarea, button, audio, video, .copy-code-button')) {
        if (t.closest('input.task-list-item-checkbox')) e.preventDefault();
        return;
      }
      e.preventDefault();
      // Tables are edited a cell at a time where they're shown (tableEditor.ts).
      const cell = this.kind === 'table' ? (t.closest('td, th') as HTMLTableCellElement | null) : null;
      if (cell && (e as MouseEvent).button !== 0) return; // right-click: the cell menu, cursor stays put
      if (cell && this.host.tableCell?.(view, el, cell)) return;
      const pos = view.posAtDOM(el);
      view.dispatch({ selection: { anchor: this.block ? pos : pos + 1 }, scrollIntoView: false });
      view.focus();
    });
    if (this.kind === 'table') {
      el.addEventListener('contextmenu', (e) => {
        const cell = (e.target as HTMLElement).closest('td, th') as HTMLTableCellElement | null;
        if (cell && this.host.tableMenu?.(view, el, cell, (e as MouseEvent).clientX, (e as MouseEvent).clientY)) {
          e.preventDefault(); // instead of VS Code's own webview menu
          e.stopPropagation();
        }
      });
    }
    el.addEventListener('click', (e) => {
      const box = (e.target as HTMLElement).closest('input.task-list-item-checkbox') as HTMLInputElement | null;
      if (!box) return;
      e.stopPropagation();
      e.preventDefault();
      toggleTaskInWidget(view, el, Number(box.dataset.line ?? -1));
    });
    return el;
  }
  ignoreEvent(): boolean {
    return true;
  }
}

/** A checkbox in a rendered callout: its data-line counts from the first line of the block. */
function toggleTaskInWidget(view: EditorView, el: HTMLElement, rel: number): void {
  if (rel < 0) return;
  const start = view.state.doc.lineAt(view.posAtDOM(el)).number;
  const n = start + rel;
  if (n > view.state.doc.lines) return;
  toggleTaskOnLine(view, view.state.doc.line(n).from);
}

const TASK = /^((?:\s*>)*\s*(?:[-*+]|\d+[.)])\s+\[)(.)\]/;

function toggleTaskOnLine(view: EditorView, pos: number): void {
  const line = view.state.doc.lineAt(pos);
  const m = TASK.exec(line.text);
  if (!m) return;
  const at = line.from + m[1].length;
  view.dispatch({ changes: { from: at, to: at + 1, insert: m[2] === ' ' ? 'x' : ' ' } });
}

/** Width of a list item's marker area: its nesting indent plus room for the bullet or checkbox.
 * The line gets the same hanging indent, so wrapped text lines up under the item's first word. */
const markerWidth = (depth: number, kind: 'bullet' | 'task' | 'number') =>
  `calc(${depth} * var(--lp-list-indent) + var(--lp-${kind}-width))`;

class CheckboxWidget extends WidgetType {
  constructor(
    readonly checked: boolean,
    readonly depth: number,
  ) {
    super();
  }
  eq(other: CheckboxWidget): boolean {
    return other.checked === this.checked && other.depth === this.depth;
  }
  toDOM(view: EditorView): HTMLElement {
    const wrap = document.createElement('span');
    wrap.className = 'lp-task-box';
    wrap.style.width = markerWidth(this.depth, 'task');
    const box = document.createElement('input');
    box.type = 'checkbox';
    box.className = 'task-list-item-checkbox';
    box.checked = this.checked;
    box.addEventListener('mousedown', (e) => e.preventDefault());
    box.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      toggleTaskOnLine(view, view.posAtDOM(wrap));
    });
    wrap.appendChild(box);
    return wrap;
  }
  ignoreEvent(): boolean {
    return true;
  }
}

class BulletWidget extends WidgetType {
  constructor(readonly depth: number) {
    super();
  }
  eq(other: BulletWidget): boolean {
    return other.depth === this.depth;
  }
  toDOM(): HTMLElement {
    const s = document.createElement('span');
    s.className = 'lp-list-bullet';
    s.style.width = markerWidth(this.depth, 'bullet');
    s.innerHTML = '<span class="list-bullet"></span>';
    return s;
  }
}

class IndentWidget extends WidgetType {
  constructor(readonly depth: number) {
    super();
  }
  eq(other: IndentWidget): boolean {
    return other.depth === this.depth;
  }
  toDOM(): HTMLElement {
    const s = document.createElement('span');
    s.className = 'lp-list-indent';
    s.style.width = `calc(${this.depth} * var(--lp-list-indent))`;
    return s;
  }
}

class RuleWidget extends WidgetType {
  eq(): boolean {
    return true;
  }
  toDOM(): HTMLElement {
    const s = document.createElement('span');
    s.className = 'lp-hr';
    s.appendChild(document.createElement('hr'));
    return s;
  }
}

const RULE = new RuleWidget();

export interface Built {
  decorations: DecorationSet;
  parts: Part[];
  links: string[];
}

/** Computes every Live Preview decoration for a state. Pure apart from reading `host` caches. */
export function buildDecorations(state: EditorState, host: LivePreviewHost, hasFocus = true): Built {
  const doc = state.doc;
  // Only a plain cursor reveals markdown. A selection shows the note as rendered, so text doesn't
  // shift under the mouse while selecting.
  const sel = hasFocus ? state.selection.ranges.filter((r) => r.empty) : [];
  /** A selection wholly inside [from, to]: Tab in a table selects a cell, which keeps it as markdown. */
  const selectedWithin = (from: number, to: number) => hasFocus && state.selection.ranges.some((r) => !r.empty && r.from >= from && r.to <= to);
  const out: Range<Decoration>[] = [];
  const parts: Part[] = [];
  const links = new Set<string>();

  const touches = (from: number, to: number) => sel.some((r) => r.from <= to && r.to >= from);
  /** Cursor strictly inside [from, to]: list markers stay drawn with the cursor beside them. */
  const inside = (from: number, to: number) => sel.some((r) => r.from > from && r.from < to);
  const touchesLines = (from: number, to: number) => touches(doc.lineAt(from).from, doc.lineAt(to).to);
  const slice = (n: { from: number; to: number }) => doc.sliceString(n.from, n.to);
  const lineClass = (pos: number, cls: string) => out.push(Decoration.line({ class: cls }).range(doc.lineAt(pos).from));
  const linesClass = (from: number, to: number, cls: string, first?: string, last?: string) => {
    const a = doc.lineAt(from).number;
    const b = doc.lineAt(to).number;
    for (let i = a; i <= b; i++) {
      const extra = (i === a && first ? ` ${first}` : '') + (i === b && last ? ` ${last}` : '');
      out.push(Decoration.line({ class: cls + extra }).range(doc.line(i).from));
    }
  };
  const hide = (from: number, to: number) => {
    if (to > from) out.push(HIDE.range(from, to));
  };
  const mark = (from: number, to: number, cls: string, attributes?: Record<string, string>) => {
    if (to > from) out.push(Decoration.mark({ class: cls, attributes }).range(from, to));
  };
  /** Hides a marker plus the single space after it (`# `, `> `). */
  const hideWithSpace = (from: number, to: number) => hide(from, doc.sliceString(to, to + 1) === ' ' ? to + 1 : to);

  /** Replaces whole lines with host-rendered HTML; false (source stays) until the HTML arrives. */
  const blockPart = (from: number, to: number, kind: string): boolean => {
    const a = doc.lineAt(from).from;
    const b = doc.lineAt(to).to;
    const src = doc.sliceString(a, b);
    const key = `b:${src}`;
    const html = host.html(key);
    if (html === undefined) {
      parts.push({ key, src, inline: false });
      return false;
    }
    if (!html.trim()) return false;
    out.push(Decoration.replace({ widget: new HtmlWidget(html, true, kind, host), block: true }).range(a, b));
    return true;
  };
  const inlinePart = (from: number, to: number, kind: string): boolean => {
    const src = doc.sliceString(from, to);
    const key = `i:${src}`;
    const html = host.html(key);
    if (html === undefined) {
      parts.push({ key, src, inline: true });
      return false;
    }
    out.push(Decoration.replace({ widget: new HtmlWidget(html, false, kind, host) }).range(from, to));
    return true;
  };

  // ---- Front matter (Properties) ----
  let fmEnd = -1;
  if (doc.lines > 1 && doc.line(1).text === '---') {
    for (let i = 2; i <= doc.lines; i++) {
      const text = doc.line(i).text;
      if (text === '---' || text === '...') {
        fmEnd = doc.line(i).to;
        break;
      }
    }
  }
  if (fmEnd >= 0 && (touches(0, fmEnd) || !blockPart(0, fmEnd, 'properties'))) linesClass(0, fmEnd, 'lp-frontmatter');

  const tree = ensureSyntaxTree(state, doc.length, 100) ?? syntaxTree(state);
  tree.iterate({
    enter: (ref) => {
      const name = ref.name;
      if (name === 'Document') return;
      if (fmEnd >= 0 && ref.from <= fmEnd) return false;
      const n: SyntaxNode = ref.node;

      if (/^ATXHeading\d$/.test(name)) {
        lineClass(n.from, `lp-heading lp-h${name.slice(-1)}`);
        if (!touchesLines(n.from, n.to)) {
          for (const m of n.getChildren('HeaderMark')) {
            if (m.from === n.from) hideWithSpace(m.from, m.to);
            else hide(doc.sliceString(m.from - 1, m.from) === ' ' ? m.from - 1 : m.from, m.to);
          }
        }
        return;
      }
      if (/^SetextHeading\d$/.test(name)) {
        const underline = n.getChild('HeaderMark');
        const level = name.slice(-1);
        if (underline) {
          if (doc.lineAt(underline.from).number > doc.lineAt(n.from).number) {
            linesClass(n.from, doc.lineAt(underline.from).from - 1, `lp-heading lp-h${level}`);
          }
          if (!touchesLines(n.from, n.to)) {
            hide(underline.from, underline.to);
            lineClass(underline.from, 'lp-setext-underline');
          }
        }
        return;
      }

      switch (name) {
        case 'Emphasis':
        case 'StrongEmphasis':
        case 'Strikethrough':
        case 'Highlight': {
          const cls = { Emphasis: 'lp-em', StrongEmphasis: 'lp-strong', Strikethrough: 'lp-strike', Highlight: 'lp-highlight' }[name];
          const markName = { Emphasis: 'EmphasisMark', StrongEmphasis: 'EmphasisMark', Strikethrough: 'StrikethroughMark', Highlight: 'HighlightMark' }[name];
          mark(n.from, n.to, cls);
          if (!touches(n.from, n.to)) for (const m of n.getChildren(markName)) hide(m.from, m.to);
          return;
        }
        case 'InlineCode': {
          const marks = n.getChildren('CodeMark');
          if (!touches(n.from, n.to) && marks.length >= 2) {
            hide(marks[0].from, marks[0].to);
            hide(marks[marks.length - 1].from, marks[marks.length - 1].to);
            mark(marks[0].to, marks[marks.length - 1].from, 'lp-inline-code');
          } else {
            mark(n.from, n.to, 'lp-inline-code lp-inline-code-source');
          }
          return false;
        }
        case 'Link': {
          const marks = n.getChildren('LinkMark');
          const url = n.getChild('URL');
          if (marks.length < 2 || !url) {
            mark(n.from, n.to, 'lp-plain'); // [^footnote], [21]-style text that isn't a link
            return false;
          }
          const href = slice(url).replace(/^<|>$/g, '');
          const external = SCHEME.test(href);
          if (touches(n.from, n.to)) {
            mark(n.from, n.to, 'lp-link-source');
            return;
          }
          hide(n.from, marks[0].to);
          hide(marks[1].from, n.to);
          mark(marks[0].to, marks[1].from, external ? 'lp-link external-link' : 'lp-link internal-link', {
            'data-lp-kind': external ? 'external' : 'internal',
            'data-lp-href': href,
          });
          return;
        }
        case 'Image':
          if (!touches(n.from, n.to)) inlinePart(n.from, n.to, 'image');
          return false;
        case 'Autolink':
          if (!touches(n.from, n.to)) {
            hide(n.from, n.from + 1);
            hide(n.to - 1, n.to);
          }
          return;
        case 'URL': {
          const parent = n.parent?.name;
          if (parent === 'Link' || parent === 'Image') return false;
          let href = slice(n);
          if (!SCHEME.test(href)) href = href.includes('@') && !href.includes('/') ? `mailto:${href}` : `https://${href}`;
          mark(n.from, n.to, 'lp-link external-link', touches(n.from, n.to) ? undefined : { 'data-lp-kind': 'external', 'data-lp-href': href });
          return false;
        }
        case 'WikiLink': {
          const inner = doc.sliceString(n.from + 2, n.to - 2);
          const target = parseWikiTarget(inner);
          const file = target.path ? host.link(target.path) : '';
          if (file === undefined) links.add(target.path);
          if (touches(n.from, n.to)) {
            mark(n.from, n.to, 'lp-link-source');
            return false;
          }
          const bar = inner.search(/\\?\|/);
          const shownFrom = bar < 0 ? n.from + 2 : n.from + 2 + bar + (inner[bar] === '\\' ? 2 : 1);
          hide(n.from, shownFrom);
          hide(n.to - 2, n.to);
          const href = target.path + (target.sub ? `#${target.sub}` : '');
          const attrs: Record<string, string> = { 'data-lp-kind': 'wiki', 'data-href': href };
          if (file) attrs['data-file'] = file;
          if (target.sub) attrs['data-sub'] = target.sub;
          mark(shownFrom, n.to - 2, file === null ? 'lp-link internal-link is-unresolved' : 'lp-link internal-link', attrs);
          return false;
        }
        case 'Embed':
          if (touches(n.from, n.to) || !inlinePart(n.from, n.to, 'embed')) mark(n.from, n.to, 'lp-link-source');
          return false;
        case 'Tag':
          mark(n.from, n.to, 'tag lp-tag', touches(n.from, n.to) ? undefined : { 'data-lp-kind': 'tag', 'data-tag': slice(n) });
          return false;
        case 'ObsidianComment':
          mark(n.from, n.to, 'lp-comment');
          return false;
        case 'InlineMath':
          if (!touches(n.from, n.to)) inlinePart(n.from, n.to, 'math');
          else mark(n.from, n.to, 'lp-math-source');
          return false;
        case 'DisplayMath': {
          if (touches(n.from, n.to)) {
            mark(n.from, n.to, 'lp-math-source');
            return false;
          }
          const whole = doc.lineAt(n.from).from === n.from && doc.lineAt(n.to).to === n.to;
          if (whole) blockPart(n.from, n.to, 'math');
          else inlinePart(n.from, n.to, 'math');
          return false;
        }
        case 'Blockquote': {
          const callout = /^\s*>\s*\[!/.test(doc.lineAt(n.from).text);
          if (callout && !touchesLines(n.from, n.to) && blockPart(n.from, n.to, 'callout')) return false;
          linesClass(n.from, n.to, callout ? 'lp-quote lp-callout-source' : 'lp-quote');
          return;
        }
        case 'QuoteMark':
          if (!touchesLines(n.from, n.to)) hideWithSpace(n.from, n.to);
          return;
        case 'Table': {
          const editing = touchesLines(n.from, n.to) || selectedWithin(doc.lineAt(n.from).from, doc.lineAt(n.to).to);
          if (!editing && blockPart(n.from, n.to, 'table')) return false;
          linesClass(n.from, n.to, 'lp-table-source');
          return false;
        }
        case 'HTMLBlock':
          if (!touchesLines(n.from, n.to) && blockPart(n.from, n.to, 'html')) return false;
          return false;
        case 'FencedCode': {
          const info = n.getChild('CodeInfo');
          const lang = info ? slice(info).trim().toLowerCase() : '';
          const shown = !touchesLines(n.from, n.to);
          if (lang === 'mermaid' && shown && blockPart(n.from, n.to, 'mermaid')) return false;
          const closed = n.getChildren('CodeMark').length >= 2;
          const first = doc.lineAt(n.from);
          const last = doc.lineAt(n.to);
          linesClass(n.from, n.to, 'lp-codeblock rt-code', 'lp-codeblock-begin', closed ? 'lp-codeblock-end' : undefined);
          if (shown) {
            hide(first.from, first.to);
            lineClass(first.from, 'lp-codeblock-fence');
            if (closed && last.number > first.number) {
              hide(last.from, last.to);
              lineClass(last.from, 'lp-codeblock-fence');
            }
            if (lang) {
              out.push(
                Decoration.widget({ widget: new LangLabel(lang), side: 1 }).range(first.to),
              );
            }
          }
          return false;
        }
        case 'HorizontalRule':
          if (!touchesLines(n.from, n.to)) out.push(Decoration.replace({ widget: RULE }).range(n.from, n.to));
          return false;
        case 'ListItem': {
          const listMark = n.getChild('ListMark');
          if (!listMark) return;
          const ordered = n.parent?.name === 'OrderedList';
          const task = n.getChild('Task');
          const taskMarker = task?.getChild('TaskMarker');
          const line = doc.lineAt(listMark.from);
          // The marker area starts after any blockquote `>`s and covers the indentation, the
          // marker and one space; it's replaced by a fixed-width widget when not being edited.
          const start = line.from + (/^(?:[ \t]*>[ \t]?)*/.exec(line.text)?.[0].length ?? 0);
          let depth = 0;
          for (let p = n.parent?.parent; p; p = p.parent) if (p.name === 'ListItem') depth++;
          const spaceAfter = (pos: number) => (doc.sliceString(pos, pos + 1) === ' ' ? pos + 1 : pos);
          let width: string | undefined;
          if (task && taskMarker) {
            const checked = /\[[^ ]\]/.test(slice(taskMarker));
            if (!inside(start, spaceAfter(taskMarker.to))) {
              if (ordered) {
                if (listMark.from > start) out.push(Decoration.replace({ widget: new IndentWidget(depth) }).range(start, listMark.from));
                out.push(Decoration.replace({ widget: new CheckboxWidget(checked, 0) }).range(taskMarker.from, spaceAfter(taskMarker.to)));
              } else {
                out.push(Decoration.replace({ widget: new CheckboxWidget(checked, depth) }).range(start, spaceAfter(taskMarker.to)));
                width = markerWidth(depth, 'task');
              }
            }
            if (checked) mark(taskMarker.to, line.to, 'lp-task-checked');
          } else if (!inside(start, spaceAfter(listMark.to))) {
            if (ordered) {
              if (listMark.from > start) out.push(Decoration.replace({ widget: new IndentWidget(depth) }).range(start, listMark.from));
              width = markerWidth(depth, 'number');
            } else {
              out.push(Decoration.replace({ widget: new BulletWidget(depth) }).range(start, spaceAfter(listMark.to)));
              width = markerWidth(depth, 'bullet');
            }
          }
          if (width) {
            out.push(
              Decoration.line({
                class: 'lp-list-line',
                attributes: { style: `padding-inline-start: ${width}; text-indent: calc(-1 * ${width})` },
              }).range(line.from),
            );
          }
          return;
        }
        case 'Escape':
          if (!touches(n.from, n.to)) hide(n.from, n.from + 1);
          return false;
      }
      return;
    },
  });

  const linkList = [...links].filter(Boolean);
  if (parts.length || linkList.length) host.request(parts, linkList);
  return { decorations: Decoration.set(out, true), parts, links: linkList };
}

class LangLabel extends WidgetType {
  constructor(readonly lang: string) {
    super();
  }
  eq(other: LangLabel): boolean {
    return other.lang === this.lang;
  }
  toDOM(): HTMLElement {
    const s = document.createElement('span');
    s.className = 'lp-code-lang';
    s.textContent = this.lang;
    return s;
  }
}

export function livePreview(host: LivePreviewHost): Extension {
  const field = StateField.define<DecorationSet>({
    create: (state) => buildDecorations(state, host, state.field(focused)).decorations,
    update(deco, tr) {
      if (
        tr.docChanged ||
        tr.selection ||
        tr.effects.some((e) => e.is(refresh) || e.is(setFocused)) ||
        syntaxTree(tr.state) !== syntaxTree(tr.startState)
      ) {
        return buildDecorations(tr.state, host, tr.state.field(focused)).decorations;
      }
      return deco;
    },
    provide: (f) => EditorView.decorations.from(f),
  });
  const clicks = EditorView.domEventHandlers({
    mousedown(e) {
      if (e.button !== 0 && e.button !== 1) return false;
      const el = (e.target as HTMLElement).closest('[data-lp-kind]') as HTMLElement | null;
      if (!el) return false;
      e.preventDefault();
      host.activate(el, e.metaKey || e.ctrlKey || e.button === 1);
      return true;
    },
  });
  return [focused, field, clicks, EditorView.focusChangeEffect.of((_state, isFocused) => setFocused.of(isFocused))];
}
