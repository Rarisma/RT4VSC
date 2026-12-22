// The editing ribbon: formatting tools in the header row (where the note title was; the tab and the
// page already show it), so it costs no height. Paragraph style and the less-used inserts are small
// menus; the writing tools (spelling, double spaces, export) sit in a "⋯" menu by the source button.
// Buttons light up for the formatting at the cursor.
import { EditorView, ViewPlugin, ViewUpdate } from '@codemirror/view';
import { syntaxTree } from '@codemirror/language';
import { InsertKind, headingLevel, insert } from './insert';
import { runFind } from './find';
import { openTablePicker } from './tablePicker';

export interface RibbonHost {
  /** Runs one of the extension's commands (spelling, export, ...). */
  command(id: string): void;
}

const svg = (d: string) =>
  `<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" class="svg-icon">${d}</svg>`;

// Lucide icons (the set Obsidian uses).
const ICONS = {
  bold: '<path d="M6 12h9a4 4 0 0 1 0 8H7a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1h7a4 4 0 0 1 0 8"/>',
  italic: '<line x1="19" x2="10" y1="4" y2="4"/><line x1="14" x2="5" y1="20" y2="20"/><line x1="15" x2="9" y1="4" y2="20"/>',
  strike: '<path d="M16 4H9a3 3 0 0 0-2.83 4"/><path d="M14 12a4 4 0 0 1 0 8H6"/><line x1="4" x2="20" y1="12" y2="12"/>',
  highlight: '<path d="m9 11-6 6v3h9l3-3"/><path d="m22 12-4.6 4.6a2 2 0 0 1-2.8 0l-5.2-5.2a2 2 0 0 1 0-2.8L14 4"/>',
  inlineCode: '<polyline points="16 18 22 12 16 6"/><polyline points="8 6 2 12 8 18"/>',
  bullet: '<path d="M3 12h.01"/><path d="M3 18h.01"/><path d="M3 6h.01"/><path d="M8 12h13"/><path d="M8 18h13"/><path d="M8 6h13"/>',
  numbered: '<path d="M10 12h11"/><path d="M10 18h11"/><path d="M10 6h11"/><path d="M4 10h2"/><path d="M4 6h1v4"/><path d="M6 18H4c0-1 2-2 2-3s-1-1.5-2-1"/>',
  task: '<path d="m3 17 2 2 4-4"/><path d="m3 7 2 2 4-4"/><path d="M13 6h8"/><path d="M13 12h8"/><path d="M13 18h8"/>',
  quote: '<path d="M17 6H3"/><path d="M21 12H8"/><path d="M21 18H8"/><path d="M3 12v6"/>',
  link: '<path d="M10 13a5 5 0 0 0 7.54.54l3-3a5 5 0 0 0-7.07-7.07l-1.72 1.71"/><path d="M14 11a5 5 0 0 0-7.54-.54l-3 3a5 5 0 0 0 7.07 7.07l1.71-1.71"/>',
  wikilink: '<path d="M16 3h3v18h-3"/><path d="M8 21H5V3h3"/>',
  plus: '<path d="M5 12h14"/><path d="M12 5v14"/>',
  more: '<circle cx="12" cy="12" r="1"/><circle cx="19" cy="12" r="1"/><circle cx="5" cy="12" r="1"/>',
  chevron: '<path d="m6 9 6 6 6-6"/>',
};

const isMac = /Mac/.test(navigator.userAgent);
const mod = isMac ? '⌘' : 'Ctrl+';

interface Button {
  kind: InsertKind;
  icon: keyof typeof ICONS;
  title: string;
  /** Syntax nodes at the cursor that light the button up. */
  active?: string[];
}

const GROUPS: Button[][] = [
  [
    { kind: 'bold', icon: 'bold', title: `Bold (${mod}B)`, active: ['StrongEmphasis'] },
    { kind: 'italic', icon: 'italic', title: `Italic (${mod}I)`, active: ['Emphasis'] },
    { kind: 'strike', icon: 'strike', title: 'Strikethrough', active: ['Strikethrough'] },
    { kind: 'highlight', icon: 'highlight', title: 'Highlight', active: ['Highlight'] },
    { kind: 'inlineCode', icon: 'inlineCode', title: 'Code', active: ['InlineCode'] },
  ],
  [
    { kind: 'bullet', icon: 'bullet', title: 'Bulleted list', active: ['BulletList'] },
    { kind: 'numbered', icon: 'numbered', title: 'Numbered list', active: ['OrderedList'] },
    { kind: 'task', icon: 'task', title: 'Checklist', active: ['Task'] },
    { kind: 'quote', icon: 'quote', title: 'Quote', active: ['Blockquote'] },
  ],
  [
    { kind: 'link', icon: 'link', title: 'Link', active: ['Link'] },
    { kind: 'wikilink', icon: 'wikilink', title: 'Internal link', active: ['WikiLink'] },
  ],
];

const STYLES = ['Normal', 'Heading 1', 'Heading 2', 'Heading 3', 'Heading 4', 'Heading 5', 'Heading 6'];

const INSERTS: { kind: InsertKind; label: string }[] = [
  { kind: 'table', label: 'Table…' },
  { kind: 'callout', label: 'Callout' },
  { kind: 'code', label: 'Code block' },
  { kind: 'math', label: 'Math block' },
  { kind: 'divider', label: 'Divider' },
];

const TOOLS: { id: string; label: string }[] = [
  { id: 'rt4vsc.markdown.fixAllSpelling', label: 'Fix all spelling…' },
  { id: 'rt4vsc.markdown.removeDoubleSpaces', label: 'Remove double spaces' },
  { id: 'rt4vsc.markdown.export', label: 'Export…' },
];

export interface MenuItem {
  label: string;
  checked?: boolean;
  className?: string;
  separatorBefore?: boolean;
  run: () => void;
}

/** A small menu under `anchor`, styled like the spelling menu; closes on any outside click. */
function openMenu(anchor: HTMLElement, items: MenuItem[]): void {
  const r = anchor.getBoundingClientRect();
  openMenuAt(r.left, r.bottom + 4, items);
  anchor.classList.add('is-open');
}

/** The same menu at a point (a right-click). Items marked `separatorBefore` start a new group. */
export function openMenuAt(x: number, y: number, items: MenuItem[]): void {
  closeMenu();
  const box = document.createElement('div');
  box.className = 'rt-menu rt-ribbon-menu';
  for (const it of items) {
    if (it.separatorBefore) box.appendChild(Object.assign(document.createElement('div'), { className: 'menu-separator' }));
    const d = document.createElement('div');
    d.className = `menu-item${it.checked ? ' is-checked' : ''}${it.className ? ' ' + it.className : ''}`;
    d.textContent = it.label;
    d.addEventListener('mousedown', (e) => {
      e.preventDefault();
      closeMenu();
      it.run();
    });
    box.appendChild(d);
  }
  document.body.appendChild(box);
  const { width, height } = box.getBoundingClientRect();
  box.style.left = `${Math.max(8, Math.min(x, window.innerWidth - width - 8))}px`;
  box.style.top = `${Math.max(8, Math.min(y, window.innerHeight - height - 8))}px`;
  setTimeout(() => {
    window.addEventListener('mousedown', onOutside, true);
    window.addEventListener('keydown', closeMenu, true);
    window.addEventListener('scroll', closeMenu, true);
    window.addEventListener('blur', closeMenu);
  });
}
function onOutside(e: MouseEvent): void {
  if (!(e.target as HTMLElement).closest('.rt-ribbon-menu')) closeMenu();
}
function closeMenu(): void {
  document.querySelectorAll('.rt-ribbon-menu').forEach((m) => m.remove());
  document.querySelectorAll('.rt-ribbon .is-open, .view-actions .is-open').forEach((b) => b.classList.remove('is-open'));
  window.removeEventListener('mousedown', onOutside, true);
  window.removeEventListener('keydown', closeMenu, true);
  window.removeEventListener('scroll', closeMenu, true);
  window.removeEventListener('blur', closeMenu);
}

function iconButton(icon: keyof typeof ICONS, title: string, onDown: (b: HTMLButtonElement) => void): HTMLButtonElement {
  const b = document.createElement('button');
  b.className = 'clickable-icon rt-ribbon-button';
  b.title = title;
  b.setAttribute('aria-label', title);
  b.innerHTML = svg(ICONS[icon]);
  // mousedown, not click: the editor keeps focus and its selection.
  b.addEventListener('mousedown', (e) => {
    e.preventDefault();
    if (e.button === 0) onDown(b);
  });
  return b;
}

/** Puts the ribbon in `header` and returns the extension that keeps its buttons current. */
export function ribbon(header: HTMLElement, getView: () => EditorView, host: RibbonHost) {
  const bar = document.createElement('div');
  bar.className = 'rt-ribbon';
  bar.setAttribute('role', 'toolbar');
  bar.setAttribute('aria-label', 'Formatting');
  const title = header.querySelector('.view-header-title-container');
  if (title) title.after(bar);
  else header.appendChild(bar);

  // Paragraph style: the current style as plain text, with a menu.
  const style = document.createElement('button');
  style.className = 'rt-ribbon-style';
  style.title = 'Paragraph style';
  const styleLabel = document.createElement('span');
  style.append(styleLabel);
  style.insertAdjacentHTML('beforeend', svg(ICONS.chevron));
  let level = 0;
  style.addEventListener('mousedown', (e) => {
    e.preventDefault();
    openMenu(
      style,
      STYLES.map((label, l) => ({ label, checked: l === level, className: l ? `is-h${l}` : '', run: () => insert(getView(), `h${l}` as InsertKind) })),
    );
  });
  bar.appendChild(style);

  const active: { el: HTMLElement; nodes: string[] }[] = [];
  for (const items of GROUPS) {
    const g = document.createElement('div');
    g.className = 'rt-ribbon-group';
    for (const it of items) {
      const b = iconButton(it.icon, it.title, () => insert(getView(), it.kind));
      if (it.active) active.push({ el: b, nodes: it.active });
      g.appendChild(b);
    }
    bar.appendChild(g);
  }
  // The last group also holds the insert menu.
  const more = iconButton('plus', 'Insert', (b) =>
    openMenu(
      b,
      INSERTS.map((i) => ({
        label: i.label,
        // A table's size is picked in a grid under the button.
        run: () => (i.kind === 'table' ? openTablePicker(getView(), b.getBoundingClientRect()) : insert(getView(), i.kind)),
      })),
    ),
  );
  bar.lastElementChild!.appendChild(more);

  // Writing tools, by the source-mode button (always there, ribbon or not).
  const actions = header.querySelector('.view-actions');
  if (actions) {
    const tools = iconButton('more', 'Writing tools', (b) =>
      openMenu(b, [
        { label: `Find and replace (${isMac ? '⌘⌥F' : 'Ctrl+H'})`, run: () => runFind(getView(), 'replace') },
        ...TOOLS.map((t) => ({ label: t.label, run: () => host.command(t.id) })),
      ]),
    );
    tools.classList.add('rt-tools-button');
    actions.prepend(tools);
  }

  const refresh = (view: EditorView) => {
    level = headingLevel(view);
    styleLabel.textContent = STYLES[level];
    const names = new Set<string>();
    for (let n: { name: string; parent: any } | null = syntaxTree(view.state).resolveInner(view.state.selection.main.head, -1); n; n = n.parent) {
      names.add(n.name);
    }
    for (const a of active) a.el.classList.toggle('is-active', a.nodes.some((n) => names.has(n)));
  };

  return ViewPlugin.fromClass(
    class {
      constructor(view: EditorView) {
        refresh(view);
      }
      update(u: ViewUpdate) {
        if (u.selectionSet || u.docChanged) refresh(u.view);
      }
    },
  );
}
