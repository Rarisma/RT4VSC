// Headless checks of what Live Preview hides, styles and renders, for a given cursor position.
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { EditorState } from '@codemirror/state';
import { Decoration } from '@codemirror/view';
import { ensureSyntaxTree } from '@codemirror/language';
import { commonmarkLanguage, markdown } from '@codemirror/lang-markdown';
import { GFM } from '@lezer/markdown';
import { LivePreviewHost, Part, buildDecorations } from '../livePreview';
import { obsidianSyntax, parseWikiTarget } from '../syntax';

/** The state with its whole document parsed, however slow the machine is. */
function parsed(s: EditorState): EditorState {
  ensureSyntaxTree(s, s.doc.length, 5000);
  return s.update({}).state;
}

function setup(html: Record<string, string> = {}, links: Record<string, string | null> = {}) {
  const requested: { parts: Part[]; links: string[] } = { parts: [], links: [] };
  const host: LivePreviewHost = {
    html: (k) => html[k],
    link: (p) => links[p],
    request: (parts, ls) => {
      requested.parts.push(...parts);
      requested.links.push(...ls);
    },
    decorate: () => {},
    activate: () => {},
  };
  const run = (doc: string, cursor = doc.length) => {
    const state = parsed(EditorState.create({
      doc,
      selection: { anchor: cursor },
      extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })],
    }));
    const built = buildDecorations(state, host);
    const items: { from: number; to: number; kind: string; cls?: string; text: string; attrs?: Record<string, string> }[] = [];
    built.decorations.between(0, doc.length, (from, to, d: Decoration) => {
      const spec = d.spec;
      const kind = spec.widget ? `widget:${spec.widget.constructor.name}` : from === to && !spec.widget ? 'line' : spec.class ? 'mark' : 'hide';
      items.push({ from, to, kind, cls: spec.class ?? spec.attributes?.class, text: doc.slice(from, to), attrs: spec.attributes });
    });
    return { items, built };
  };
  return { run, requested };
}

const hidden = (items: { kind: string; text: string }[]) => items.filter((i) => i.kind === 'hide').map((i) => i.text);
const marks = (items: { kind: string; cls?: string; text: string }[], cls: string) =>
  items.filter((i) => i.kind === 'mark' && i.cls?.split(' ').includes(cls)).map((i) => i.text);

test('parseWikiTarget splits path, subpath and alias', () => {
  assert.deepEqual(parseWikiTarget('Note#Head|Shown'), { path: 'Note', sub: 'Head', alias: 'Shown' });
  assert.deepEqual(parseWikiTarget('Note\\|x'), { path: 'Note', sub: '', alias: 'x' });
  assert.deepEqual(parseWikiTarget('#^block'), { path: '', sub: '^block', alias: undefined });
});

test('emphasis markers hide away from the cursor and show when it touches them', () => {
  const { run } = setup();
  const doc = 'Some *italic* and **bold** and ==marked== and ~~gone~~ and `code`\n\nend';
  const away = run(doc).items;
  assert.deepEqual(hidden(away), ['*', '*', '**', '**', '==', '==', '~~', '~~', '`', '`']);
  assert.deepEqual(marks(away, 'lp-em'), ['*italic*']);
  assert.deepEqual(marks(away, 'lp-highlight'), ['==marked==']);
  assert.deepEqual(marks(away, 'lp-inline-code'), ['code']);
  const inItalic = run(doc, doc.indexOf('italic') + 2).items;
  assert.ok(!hidden(inItalic).includes('*'));
  assert.ok(hidden(inItalic).includes('**'));
});

test('the tab-indented italic line is a paragraph with emphasis, not code', () => {
  const { run } = setup();
  const doc = '### Garden:\n\n\t*Water the ferns twice a week*\n\nx';
  const { items } = run(doc);
  assert.deepEqual(marks(items, 'lp-em'), ['*Water the ferns twice a week*']);
  assert.equal(items.filter((i) => i.cls?.includes('lp-codeblock')).length, 0);
  assert.ok(items.some((i) => i.kind === 'line' && i.cls === 'lp-heading lp-h3'));
  assert.ok(hidden(items).includes('### '));
});

test('heading marks reveal only while the cursor is on that line', () => {
  const { run } = setup();
  const doc = '# Title\nbody';
  assert.deepEqual(hidden(run(doc).items), ['# ']);
  assert.deepEqual(hidden(run(doc, 3).items), []);
});

test('wikilinks: brackets and target hidden, alias shown, resolution requested then used', () => {
  const s = setup();
  const doc = 'See [[Alpha#Goals|the goals]] and [[Missing]].\n\nx';
  const first = s.run(doc).items;
  assert.deepEqual(s.requested.links.sort(), ['Alpha', 'Missing']);
  assert.deepEqual(hidden(first), ['[[Alpha#Goals|', ']]', '[[', ']]']);
  const resolved = setup({}, { Alpha: '/v/Alpha.md', Missing: null }).run(doc).items;
  const links = resolved.filter((i) => i.kind === 'mark' && i.cls?.includes('internal-link'));
  assert.equal(links[0].text, 'the goals');
  assert.equal(links[0].attrs?.['data-file'], '/v/Alpha.md');
  assert.equal(links[0].attrs?.['data-sub'], 'Goals');
  assert.equal(links[1].text, 'Missing');
  assert.match(links[1].cls ?? '', /is-unresolved/);
  const inside = s.run(doc, doc.indexOf('Alpha') + 1).items;
  assert.deepEqual(hidden(inside), ['[[', ']]']);
});

test('markdown links and bare URLs are clickable links', () => {
  const { run } = setup();
  const doc = '- [1] [https://example.org/x](https://example.org/x) and https://example.com\n\nx';
  const { items } = run(doc);
  const ext = items.filter((i) => i.attrs?.['data-lp-kind'] === 'external');
  assert.deepEqual(ext.map((i) => i.attrs?.['data-lp-href']), ['https://example.org/x', 'https://example.com']);
  assert.ok(hidden(items).includes('['));
  assert.ok(hidden(items).includes('](https://example.org/x)'));
});

test('bullets and checkboxes become widgets; checked tasks are struck through', () => {
  const { run } = setup();
  const doc = '- plain\n- [ ] todo\n- [x] done\n\nx';
  const { items } = run(doc);
  assert.equal(items.filter((i) => i.kind === 'widget:BulletWidget').length, 1);
  const boxes = items.filter((i) => i.kind === 'widget:CheckboxWidget');
  assert.deepEqual(boxes.map((b) => b.text), ['- [ ] ', '- [x] ']);
  assert.deepEqual(marks(items, 'lp-task-checked'), [' done']);
});

test('callouts, tables, math, embeds and properties render via the host once HTML exists', () => {
  const doc = '---\ntags: [a]\n---\n> [!note] Hi\n> body\n\n| a | b |\n| - | - |\n| 1 | 2 |\n\n$$\nx^2\n$$\n\nInline $y$ and ![[cat.png]]\n\nend';
  const s = setup();
  s.run(doc);
  const keys = s.requested.parts.map((p) => p.key);
  assert.deepEqual(keys, [
    'b:---\ntags: [a]\n---',
    'b:> [!note] Hi\n> body',
    'b:| a | b |\n| - | - |\n| 1 | 2 |',
    'b:$$\nx^2\n$$',
    'i:$y$',
    'i:![[cat.png]]',
  ]);
  const html = Object.fromEntries(keys.map((k) => [k, `<div>${k}</div>`]));
  const { items } = setup(html).run(doc);
  const widgets = items.filter((i) => i.kind === 'widget:HtmlWidget').map((i) => i.text);
  assert.deepEqual(widgets, keys.map((k) => k.slice(2)));
  // Cursor inside the callout shows its source instead.
  const inCallout = setup(html).run(doc, doc.indexOf('body')).items;
  assert.ok(!inCallout.some((i) => i.kind === 'widget:HtmlWidget' && i.text.startsWith('> [!note]')));
  assert.ok(inCallout.some((i) => i.kind === 'line' && i.cls?.includes('lp-callout-source')));
});

test('fenced code keeps its text, hides fences away from the cursor, and labels the language', () => {
  const { run } = setup();
  const doc = 'a\n\n```python\nprint(1)\n```\n\nb';
  const { items } = run(doc);
  assert.deepEqual(hidden(items), ['```python', '```']);
  assert.ok(items.some((i) => i.kind === 'widget:LangLabel'));
  assert.equal(items.filter((i) => i.kind === 'line' && i.cls?.split(' ')[0] === 'lp-codeblock').length, 3);
  assert.equal(items.filter((i) => i.kind === 'line' && i.cls === 'lp-codeblock-fence').length, 2);
});

test('tags, comments and front-matter-free horizontal rules', () => {
  const { run } = setup();
  const doc = 'Tagged #garden/notes and %%secret%% text\n\n---\n\nx';
  const { items } = run(doc);
  assert.deepEqual(marks(items, 'lp-tag'), ['#garden/notes']);
  assert.deepEqual(marks(items, 'lp-comment'), ['%%secret%%']);
  assert.ok(items.some((i) => i.kind === 'widget:RuleWidget'));
});

test('without focus nothing is revealed, even where the cursor sits', () => {
  const requested: Part[] = [];
  const host: LivePreviewHost = { html: () => undefined, link: () => undefined, request: (p) => requested.push(...p), decorate() {}, activate() {} };
  const doc = '# Title\n\n*it*';
  const state = parsed(EditorState.create({ doc, selection: { anchor: 2 }, extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })] }));
  const texts = (focus: boolean) => {
    const out: string[] = [];
    buildDecorations(state, host, focus).decorations.between(0, doc.length, (f, t, d) => {
      if (!d.spec.widget && !d.spec.class && f !== t) out.push(doc.slice(f, t));
    });
    return out;
  };
  assert.deepEqual(texts(true), ['*', '*']);
  assert.deepEqual(texts(false), ['# ', '*', '*']);
});

test('nested list items: marker area covers the indentation and gets a matching hanging indent', () => {
  const { run } = setup();
  const doc = '- top\n\t- nested long line\n> - quoted\n1. one\n\t1. sub\n\nx';
  const { items } = run(doc);
  const bullets = items.filter((i) => i.kind === 'widget:BulletWidget');
  assert.deepEqual(bullets.map((b) => b.text), ['- ', '\t- ', '- ']);
  const lines = items.filter((i) => i.kind === 'line' && i.cls === 'lp-list-line');
  assert.equal(lines.length, 5);
  assert.match(lines[1].attrs?.style ?? '', /calc\(1 \* var\(--lp-list-indent\)/);
  assert.ok(items.some((i) => i.kind === 'widget:IndentWidget' && i.text === '\t'));
});

test('spell check looks at prose only: not code, links, tags, math, front matter, acronyms or paths', async () => {
  const { proseWords } = await import('../spell');
  const doc = '---\ntitle: Notez\n---\nThe Fourms meetng uses `torch.compile` and LaTeX on ' +
    'file.md, see [[Attenshun Paper|my notez]] and [lnk](https://exampel.com) #tagz $\\alfa$ ' +
    'https://foo.bar/bazz e.g. 2024abc. It ends here.\n\n```python\nimprt os\n```\n';
  const state = parsed(EditorState.create({ doc, extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })] }));
  const words = proseWords(state, 0, doc.length).map((w) => w.word);
  for (const w of ['Fourms', 'meetng', 'uses', 'and', 'lnk', 'ends', 'here']) assert.ok(words.includes(w), `missing ${w}`);
  for (const w of ['Notez', 'torch', 'compile', 'LaTeX', 'file', 'md', 'Attenshun', 'notez', 'exampel', 'tagz', 'alfa', 'bazz', 'imprt'])
    assert.ok(!words.includes(w), `should skip ${w}`);
});

test('selecting text reveals nothing, and bullets stay bullets with the cursor at the line start', () => {
  const { run } = setup();
  const doc = '- some **bold** item\n- next\n\nx';
  // A selection across the bold word (anchor 2, head 20): markers stay hidden.
  const state = parsed(EditorState.create({
    doc,
    selection: { anchor: 2, head: 20 },
    extensions: [markdown({ base: commonmarkLanguage, extensions: [GFM, obsidianSyntax] })],
  }));
  const host: LivePreviewHost = { html: () => undefined, link: () => undefined, request() {}, decorate() {}, activate() {} };
  const hiddenTexts: string[] = [];
  let bullets = 0;
  buildDecorations(state, host, true).decorations.between(0, doc.length, (f, t, d) => {
    if (d.spec.widget?.constructor.name === 'BulletWidget') bullets++;
    else if (!d.spec.widget && !d.spec.class && f !== t) hiddenTexts.push(doc.slice(f, t));
  });
  assert.deepEqual(hiddenTexts, ['**', '**']);
  assert.equal(bullets, 2);
  // Cursor at the very start of a list line, or right after its marker: bullet still drawn.
  assert.equal(run(doc, 0).items.filter((i) => i.kind === 'widget:BulletWidget').length, 2);
  assert.equal(run(doc, 2).items.filter((i) => i.kind === 'widget:BulletWidget').length, 2);
});

test('insert: lists replace existing markers, blocks go on their own lines, formatting toggles', async () => {
  const { insert, insertTable } = await import('../insert');
  // A minimal stand-in for EditorView: insert() only reads state and calls dispatch/focus.
  const fake = (doc: string, anchor: number, head = anchor) => {
    const v = {
      state: EditorState.create({ doc, selection: { anchor, head } }),
      dispatch(tr: { state: EditorState }) {
        v.state = tr.state;
      },
      focus() {},
    };
    return v;
  };
  let v = fake('- one\n- two', 0, 9);
  insert(v as never, 'task');
  assert.equal(v.state.doc.toString(), '- [ ] one\n- [ ] two');
  insert(v as never, 'numbered');
  assert.equal(v.state.doc.toString(), '1. one\n2. two');

  // Insert Table opens a size picker in the editor; this is what picking 3 x 3 does.
  v = fake('Some text', 4);
  insertTable(v as never, 3, 3);
  assert.match(v.state.doc.toString(), /^Some text\n\n\| Column 1 \| Column 2 \| Column 3 \|\n\| -------- \|/);
  const sel = v.state.selection.main;
  assert.equal(v.state.sliceDoc(sel.from, sel.to), 'Column 1');
  // Text right after keeps a blank line, or it would become a table row.
  v = fake('Some text\nNext paragraph', 4);
  insertTable(v as never, 2, 2);
  assert.match(v.state.doc.toString(), /\|\n\nNext paragraph$/);

  v = fake('word here', 0, 4);
  insert(v as never, 'bold');
  assert.equal(v.state.doc.toString(), '**word** here');
  insert(v as never, 'bold');
  assert.equal(v.state.doc.toString(), 'word here');

  v = fake('', 0);
  insert(v as never, 'callout');
  assert.equal(v.state.doc.toString(), '> [!note]\n> ');
});
