import * as assert from 'node:assert/strict';
import * as path from 'node:path';
import { test } from 'node:test';
import { NoteRenderer } from '../markdown/render';
import { extractSection, stripComments } from '../markdown/source';
import { Vault, findVaultRoot } from '../vault';

const ROOT = '/vault';
const files: Record<string, string> = {
  'Home.md': '',
  'Projects/Alpha.md': '# Alpha\nIntro text\n## Goals\n- ship it ^goal1\n## Risks\nNone\n',
  'Projects/Notes.md': 'project notes',
  'Archive/Notes.md': 'archived notes',
  'Loop.md': 'before ![[Loop2]] after',
  'Loop2.md': '![[Loop]]',
  'img/cat.png': '',
  'paper.pdf': '',
};
const vault = new Vault(ROOT, () => Object.keys(files).map((f) => path.join(ROOT, f)));
/** A file's name in `files`, which is written with `/` on every system. */
const rel = (file: string) => path.relative(ROOT, file).split(path.sep).join('/');
const renderer = new NoteRenderer({
  resolve: (link, from) => vault.resolve(link, from),
  read: (file) => files[rel(file)],
  resourceUrl: (file) => `res://${rel(file)}`,
});
/** The note's HTML, with the file paths in it written with `/` so the tests read the same on Windows. */
const render = (src: string, file = 'Home.md') =>
  renderer.render(src, path.join(ROOT, file)).html.replace(/data-file="[^"]*"/g, (attr) => attr.split(path.sep).join('/'));

test('vault resolves by name, path, relative path, case-insensitively', () => {
  const home = path.join(ROOT, 'Home.md');
  assert.equal(vault.resolve('alpha', home), path.join(ROOT, 'Projects/Alpha.md'));
  assert.equal(vault.resolve('Projects/Alpha', home), path.join(ROOT, 'Projects/Alpha.md'));
  assert.equal(vault.resolve('cat.png', home), path.join(ROOT, 'img/cat.png'));
  assert.equal(vault.resolve('Missing', home), undefined);
  // Two notes called "Notes": the one beside the linking note wins.
  assert.equal(vault.resolve('Notes', path.join(ROOT, 'Archive/x.md')), path.join(ROOT, 'Archive/Notes.md'));
  assert.equal(vault.resolve('../Archive/Notes.md', path.join(ROOT, 'Projects/Alpha.md')), path.join(ROOT, 'Archive/Notes.md'));
  assert.equal(vault.newNotePath('New idea'), path.join(ROOT, 'New idea.md'));
});

test('findVaultRoot walks up to the folder holding .obsidian', () => {
  const dirs = new Set([path.resolve('/a/b/.obsidian')]);
  assert.equal(findVaultRoot('/a/b/c/d/note.md', (p) => dirs.has(p)), path.resolve('/a/b'));
  assert.equal(findVaultRoot('/x/note.md', (p) => dirs.has(p)), undefined);
});

test('wikilinks: resolved, unresolved, alias, heading', () => {
  const html = render('[[Alpha]] [[Nope]] [[Alpha|the A]] [[Alpha#Goals]] [[#Local]]');
  assert.match(html, /<a class="internal-link" href="#" data-href="Alpha" data-file="\/vault\/Projects\/Alpha.md">Alpha<\/a>/);
  assert.match(html, /class="internal-link is-unresolved" href="#" data-href="Nope">Nope</);
  assert.match(html, />the A</);
  assert.match(html, /data-sub="Goals">Alpha &gt; Goals</);
  assert.match(html, /data-file="\/vault\/Home.md" data-sub="Local">Local</);
});

test('wikilink alias inside a table uses \\|', () => {
  const html = render('| a | b |\n|---|---|\n| [[Alpha\\|A]] | x |');
  assert.match(html, /<td><a class="internal-link"[^>]*>A<\/a><\/td>/);
});

test('embeds: note, section, block, image with size, pdf, loops', () => {
  const note = render('![[Alpha]]');
  assert.match(note, /class="internal-embed markdown-embed"/);
  assert.match(note, /Intro text/);
  assert.doesNotMatch(note, /<p><div/);

  const section = render('![[Alpha#Goals]]');
  assert.match(section, /ship it/);
  assert.doesNotMatch(section, /Intro text|None/);

  const block = render('![[Alpha#^goal1]]');
  assert.match(block, /ship it/);
  assert.doesNotMatch(block, /ship it \^goal1/);

  assert.match(render('![[cat.png|300]]'), /<img src="res:\/\/img\/cat.png" alt="cat.png" width="300">/);
  assert.match(render('![[paper.pdf]]'), /file-embed[\s\S]*paper.pdf/);

  const loop = render(files['Loop.md'], 'Loop.md');
  assert.match(loop, /is-loop/);
});

test('callouts with custom title, alias type and folding', () => {
  const html = render('> [!tip]- Read **this**\n> body text\n\n> [!faq]\n> q?');
  assert.match(html, /<details class="callout is-collapsible" data-callout="tip" data-callout-kind="tip"/);
  assert.doesNotMatch(html, /data-callout="tip"[^>]* open/);
  assert.match(html, /Read <strong>this<\/strong>/);
  assert.match(html, /<div class="callout-content">\s*<p[^>]*>body text<\/p>/);
  assert.match(html, /data-callout="faq" data-callout-kind="question"[\s\S]*>Faq</);
});

test('task checkboxes carry the real source line, past front-matter', () => {
  const src = '---\ntags: [a]\n---\n- [ ] todo\n- [x] done\n- normal';
  const html = render(src);
  assert.match(html, /data-line="3"><input type="checkbox" class="task-list-item-checkbox" data-file="\/vault\/Home.md" data-line="3">todo/);
  assert.match(html, /class="task-list-item is-checked" data-task="x"[^>]*><input[^>]*data-line="4" checked>done/);
  assert.match(html, /<ul class="contains-task-list"/);
});

test('highlights, comments, tags, math, mermaid, code', () => {
  const html = render(
    'a ==hi== b %%secret%% c #tag/sub not#tag #123\n\n%%\nhidden\nblock\n%%\n\n$e^x$ costs $5 and $10\n\n$$\nx^2\n$$\n\n```mermaid\ngraph TD; A-->B\n```\n\n```ts\nconst x = 1\n```',
  );
  assert.match(html, /<mark>hi<\/mark>/);
  assert.doesNotMatch(html, /secret|hidden\s*block/);
  assert.match(html, /<a href="#" class="tag" data-tag="#tag\/sub">#tag\/sub<\/a>/);
  assert.doesNotMatch(html, /data-tag="#123"|data-tag="#tag" /);
  assert.match(html, /class="math math-inline"><span class="katex"/);
  assert.match(html, /costs \$5 and \$10/);
  assert.match(html, /class="math math-block"/);
  assert.match(html, /<pre class="mermaid"[^>]*>graph TD; A--&gt;B/);
  assert.match(html, /<pre class="language-ts"><code[^>]*class="language-ts"><span class="hljs-keyword">const<\/span>/);
});

test('properties block from front-matter', () => {
  const html = render('---\ntags: [garden, books]\ndue: 2030-01-31\ndone: false\nrelated: "[[Alpha]]"\n---\nbody');
  assert.match(html, /class="metadata-container"/);
  assert.match(html, /data-tag="#garden">garden</);
  assert.match(html, /2030-01-31/);
  assert.match(html, /<input type="checkbox" disabled>/);
  assert.match(html, /data-property-key="related"[\s\S]*class="internal-link"/);
  assert.match(html, /<div class="inline-title">Home<\/div>/);
});

test('markdown links to notes are internal; web links external; bare URLs linkified', () => {
  const html = render('[a](Projects/Alpha.md) [b](https://x.org) see https://arxiv.org/abs/1234.5678');
  assert.match(html, /<a href="#" class="internal-link" data-href="Projects\/Alpha.md" data-file="\/vault\/Projects\/Alpha.md">a<\/a>/);
  assert.match(html, /<a href="https:\/\/x.org" class="external-link"/);
  assert.match(html, /<a href="https:\/\/arxiv.org\/abs\/1234.5678" class="external-link"/);
});

test('extractSection: nested headings and missing ones', () => {
  const src = '# A\n## B\nb text\n# C\n## B\nc-b text';
  assert.equal(extractSection(src, 'C#B')!.text, '## B\nc-b text');
  assert.equal(extractSection(src, 'B')!.startLine, 1);
  assert.equal(extractSection(src, 'Nope'), undefined);
});

test('stripComments keeps fenced %% and line count', () => {
  const src = 'a %%x%% b\n```\n%% kept %%\n```\n%%\ny\n%%\nz';
  const out = stripComments(src);
  assert.equal(out.split('\n').length, src.split('\n').length);
  assert.match(out, /%% kept %%/);
  assert.doesNotMatch(out, /\by\b/);
});

test('footnotes appear once, not inside callouts, properties or embeds', () => {
  const html = render('---\nstatus: x\n---\nText[^1]\n\n> [!note] Title\n> body\n\n![[Alpha#Goals]]\n\n[^1]: The note.');
  assert.equal(html.match(/footnote-backref/g)?.length, 1);
  assert.equal(html.match(/<section class="footnotes"/g)?.length, 1);
});

test('tab-indented lines are paragraphs, not code blocks (as in Obsidian)', () => {
  const html = render('### Garden:\n\n\t*Water the ferns twice a week*\n');
  assert.match(html, /<em>Water the ferns twice a week<\/em>/);
  assert.doesNotMatch(html, /<pre/);
});

test('part(): blocks and inline pieces for the editing view', () => {
  const file = path.join(ROOT, 'Home.md');
  const callout = renderer.part('> [!todo] Tasks\n> - [ ] one\n> - [x] two', file, false).html;
  assert.match(callout, /callout/);
  assert.match(callout, /data-line="1"/);
  assert.match(callout, /data-line="2"/);
  const props = renderer.part('---\ntags: [a, b]\n---', file, false).html;
  assert.match(props, /metadata-container/);
  const embed = renderer.part('![[cat.png|200]]', file, true);
  assert.match(embed.html, /<img src="res:\/\/img\/cat.png"[^>]*width="200"/);
  const note = renderer.part('![[Alpha#Goals]]', file, true);
  assert.match(note.html, /markdown-embed/);
  assert.ok(note.deps.has(path.join(ROOT, 'Projects/Alpha.md')));
  assert.match(renderer.part('$x^2$', file, true).html, /katex/);
});

test('LaTeX \\( \\) and \\[ \\] delimiters render as math; other escapes still escape', () => {
  const html = render('Inline \\(a^2\\) here.\n\n\\[\nc^2 = a^2 + b^2\n\\]\n\nAnd \\[x\\] mid-line, but \\* stays a star.');
  assert.match(html, /class="math math-inline"><span class="katex"><span class="katex-mathml"><math[^>]*><semantics><mrow><msup><mi>a/);
  assert.match(html, /class="math math-block"[^>]*><span class="katex-display">/);
  assert.match(html, /mid-line|katex-display/);
  assert.ok(html.includes('* stays a star'), html);
  assert.ok(!html.includes('\\('), 'delimiters are consumed');
});
