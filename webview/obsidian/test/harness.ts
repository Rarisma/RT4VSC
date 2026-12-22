// Dev-only: builds a static page that runs the real webview scripts against a note, with every
// rendered piece precomputed, so the editor can be screenshotted in a browser. Not shipped.
import * as fs from 'node:fs';
import * as path from 'node:path';
import { EditorSelection, EditorState } from '@codemirror/state';
import { commonmarkLanguage, markdown } from '@codemirror/lang-markdown';
import { GFM } from '@lezer/markdown';
import { buildDecorations } from '../livePreview';
import { obsidianSyntax, parseWikiTarget } from '../syntax';
import { NoteRenderer } from '../../../src/obsidian/markdown/render';
import { Vault } from '../../../src/obsidian/vault';
import { SpellChecker } from '../../../src/obsidian/spell';
import { proseWords } from '../spell';

const [vaultRoot, note, theme, out, repo] = process.argv.slice(2);
const file = path.join(vaultRoot, note);
const text = fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n');
const vault = new Vault(vaultRoot);
const r = new NoteRenderer({
  resolve: (l, f) => vault.resolve(l, f),
  read: (f) => { try { return fs.readFileSync(f, 'utf8'); } catch { return undefined; } },
  resourceUrl: (f) => 'file://' + f,
});
const html: Record<string, string> = {};
const parts = new Map<string, { src: string; inline: boolean }>();
const host = { html: () => undefined, link: () => undefined, request: (ps: any[]) => ps.forEach((p) => parts.set(p.key, p)), decorate() {}, activate() {} };
for (const anchor of [0, text.length]) {
  const state = EditorState.create({ doc: text, selection: EditorSelection.single(anchor), extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })] });
  buildDecorations(state, host as any);
}
for (const [k, p] of parts) html[k] = r.part(p.src, file, p.inline).html;
const links: Record<string, string | null> = {};
for (const m of text.matchAll(/\[\[([^\]]+)\]\]/g)) { const t = parseWikiTarget(m[1]).path; if (t) links[t] = vault.resolve(t, file) ?? null; }
const spellState = EditorState.create({ doc: text, extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })] });
const spell = new SpellChecker(path.join(repo, 'dist/obsidian/dict'), [path.join(repo, 'media/obsidian/dict/technical.txt')]);
const allWords = [...new Set(proseWords(spellState, 0, text.length).map((w) => w.word))];
const BAD = spell.misspelled('en', allWords);
const SUGG = Object.fromEntries(BAD.map((w) => [w, spell.suggest('en', w)]));
const page = `<!DOCTYPE html><html><head><meta charset="utf-8">
<link rel="stylesheet" href="file://${repo}/dist/obsidian/katex/katex.min.css">
<link rel="stylesheet" href="file://${repo}/media/shared/theme.css">
<link rel="stylesheet" href="file://${repo}/media/obsidian/reader.css">${process.env.THEME_CSS ? `<link rel="stylesheet" href="file://${process.env.THEME_CSS}">` : ''}</head>
<body class="obsidian-reader vscode-${theme}">
<div class="view-header"><div class="view-header-nav-buttons"><button class="clickable-icon" id="nav-back" disabled></button><button class="clickable-icon" id="nav-forward" disabled></button></div>
<div class="view-header-title-container"><span class="view-header-breadcrumb" id="breadcrumb"></span><span class="view-header-title" id="title"></span></div>
<div class="view-actions"><button class="clickable-icon" id="source"></button></div></div>
<div class="markdown-source-view"><div class="markdown-source-sizer"><div class="inline-title" id="edit-title"></div><div id="editor"></div></div></div>
<script>
const HTML = ${JSON.stringify(html)}, LINKS = ${JSON.stringify(links)}, BAD = new Set(${JSON.stringify(BAD)}), SUGG = ${JSON.stringify(SUGG)};
const CURSOR = Number(new URLSearchParams(location.search).get('cursor') || -1);
// Headless browsers never focus the window; VS Code's webview is focused while you type in it.
document.hasFocus = () => true;
window.acquireVsCodeApi = () => ({
  postMessage(m) {
    (window.POSTED ||= []).push(m.type);
    const send = (x) => setTimeout(() => window.postMessage(x, '*'), 0);
    if (m.type === 'ready') send({ type: 'init', text: ${JSON.stringify(text)}, title: ${JSON.stringify(path.basename(note, '.md'))}, folder: '', settings: ${process.env.SETTINGS || '{}'}, focus: CURSOR >= 0 });
    window.HARNESS_REPLY?.(m, send); // from the HARNESS_SCRIPT file, if one is given
    if (m.type === 'change' && m.seq && !window.NO_ACK) send({ type: 'ack', seq: m.seq });
    if (m.type === 'spellCheck') send({ type: 'spellAnswer', bad: m.words.filter((w) => BAD.has(w)), ok: m.words.filter((w) => !BAD.has(w)) });
    if (m.type === 'spellSuggest') send({ type: 'spellSuggestions', id: m.id, suggestions: SUGG[m.word] || [] });
    if (m.type === 'need') {
      const h = {}, l = {};
      for (const p of m.parts) h[p.key] = HTML[p.key] ?? window.renderTablePart?.(p.src) ?? '<span class="render-error">not prerendered</span>';
      for (const k of m.links) l[k] = k in LINKS ? LINKS[k] : null;
      send({ type: 'have', html: h, links: l });
    }
  },
  getState() { return {}; }, setState() {},
});
</script>
${process.env.HARNESS_SCRIPT ? `<script src="file://${process.env.HARNESS_SCRIPT}"></script>` : ''}
<script src="file://${repo}/media/obsidian/reader.js" data-mermaid="file://${repo}/dist/obsidian/mermaid.min.js"></script>
${process.env.HARNESS_TABLES ? `<script src="file://${process.env.HARNESS_TABLES}"></script>` : ''}
<script src="file://${repo}/dist/obsidian/editor.js"></script>
</body></html>`;
fs.writeFileSync(out, page);
