import * as assert from 'node:assert/strict';
import * as path from 'node:path';
import { test } from 'node:test';
import { toPandocMarkdown } from '../export';
import { Vault } from '../vault';

const ROOT = '/vault';
const files: Record<string, string> = {
  'Home.md': '',
  'Projects/Alpha.md': '---\ntitle: Alpha doc\n---\n# Alpha\nIntro text\n## Goals\n- ship it ^goal1\n## Risks\nNone\n',
  'Inner.md': 'inner ==hi== [[Alpha]]',
  'Outer.md': '![[Inner]]',
  'Loop.md': 'before ![[Loop2]] after',
  'Loop2.md': '![[Loop]]',
  'img/cat.png': '',
  'img/my pic.jpg': '',
  'paper.pdf': '',
};
const vault = new Vault(ROOT, () => Object.keys(files).map((f) => path.join(ROOT, f)));
/** A file's name in `files`, which is written with `/` on every system. */
const rel = (file: string) => path.relative(ROOT, file).split(path.sep).join('/');
const host = {
  resolve: (link: string, from: string) => vault.resolve(link, from),
  read: (file: string) => files[rel(file)],
};
const convert = (src: string, file = 'Home.md') => toPandocMarkdown(src, path.join(ROOT, file), host);
const md = (src: string, file = 'Home.md') => convert(src, file).markdown;

test('wikilinks become plain text: name, alias, heading, block, same-note heading', () => {
  const out = convert('[[Alpha]] / [[Alpha|the A]] / [[Projects/Alpha#Goals]] / [[Alpha#^goal1]] / [[#Local]]');
  assert.equal(out.markdown, 'Alpha / the A / Alpha > Goals / Alpha / Local');
  assert.deepEqual(out.warnings, []);
  assert.doesNotMatch(out.markdown, /\.md|\]\(/);
});

test('unresolved wikilink keeps its text and warns', () => {
  const out = convert('see [[Nope]]');
  assert.equal(out.markdown, 'see Nope');
  assert.equal(out.warnings.length, 1);
  assert.match(out.warnings[0], /Home\.md: unresolved link \[\[Nope\]\]/);
});

test('wikilink alias inside a table uses \\|', () => {
  assert.equal(md('| a | b |\n|---|---|\n| [[Alpha\\|A]] | x |'), '| a | b |\n|---|---|\n| A | x |');
});

test('image embeds: absolute path, width, width x height, resources', () => {
  const out = convert('![[cat.png|300]]\n\n![[my pic.jpg|300x200]]\n\n![[cat.png]]');
  assert.equal(
    out.markdown,
    '![](</vault/img/cat.png>){width=300px}\n\n![](</vault/img/my pic.jpg>){width=300px height=200px}\n\n![](</vault/img/cat.png>)',
  );
  assert.deepEqual(out.resources, [path.join(ROOT, 'img/cat.png'), path.join(ROOT, 'img/my pic.jpg')]);
  assert.deepEqual(out.warnings, []);
});

test('unresolved embed is left as its name with a warning', () => {
  const out = convert('Look: ![[missing.png|200]]');
  assert.equal(out.markdown, 'Look: missing.png');
  assert.equal(out.warnings.length, 1);
  assert.match(out.warnings[0], /unresolved embed !\[\[missing\.png\|200\]\]/);
  assert.deepEqual(out.resources, []);
});

test('non-markdown, non-image embed becomes a mention with a warning', () => {
  const out = convert('![[paper.pdf]]');
  assert.equal(out.markdown, 'paper.pdf');
  assert.match(out.warnings[0], /paper\.pdf can't be embedded/);
  assert.deepEqual(out.resources, [path.join(ROOT, 'paper.pdf')]);
});

test('note embed is inlined without its front matter, converted recursively', () => {
  const out = md('Before\n\n![[Alpha]]\n\nAfter');
  // A blank line goes before `## Goals`: Pandoc won't start a heading right after a paragraph.
  assert.equal(out, 'Before\n\n# Alpha\nIntro text\n\n## Goals\n- ship it\n## Risks\nNone\n\nAfter');
  assert.doesNotMatch(out, /title: Alpha doc|\^goal1|---/);

  // Two levels: Outer embeds Inner, whose own syntax is converted too.
  assert.equal(md('![[Outer]]').trim(), 'inner [hi]{.mark} Alpha');
});

test('section and block embeds inline just that part', () => {
  const section = md('![[Alpha#Goals]]');
  assert.match(section, /## Goals\n- ship it/);
  assert.doesNotMatch(section, /Intro text|Risks|None/);

  assert.equal(md('![[Alpha#^goal1]]').trim(), '- ship it');

  const missing = convert('![[Alpha#Nowhere]]');
  assert.equal(missing.markdown, 'Alpha > Nowhere');
  assert.match(missing.warnings[0], /not found in Alpha\.md/);
});

test('embeds inside blockquotes and list items keep the prefix', () => {
  assert.equal(md('> ![[Alpha#Goals]]'), '> ## Goals\n> - ship it\n>');
  assert.equal(md('> quote\n> ![[Alpha#^goal1]]\n> more'), '> quote\n>\n> - ship it\n>\n> more');
  assert.equal(md('- ![[Alpha#Goals]]'), '- ## Goals\n  - ship it');
});

test('embed cycles warn and emit nothing for the repeated embed', () => {
  const out = convert(files['Loop.md'], 'Loop.md');
  assert.equal(out.markdown, 'before  after');
  assert.equal(out.warnings.length, 1);
  assert.match(out.warnings[0], /embed cycle at !\[\[Loop\]\] \(Loop -> Loop2 -> Loop\)/);
});

test('highlights become [..]{.mark}', () => {
  assert.equal(md('a ==hi there== b ==x=='), 'a [hi there]{.mark} b [x]{.mark}');
  assert.equal(md('a === b'), 'a === b');
});

test('callouts become a blockquote with a bold title', () => {
  assert.equal(md('> [!tip]- Read **this**\n> body text'), '> **Read this**\n>\n> body text');
  assert.equal(md('> [!note]\n> body'), '> **Note**\n>\n> body');
  assert.equal(md('> [!warning]+'), '> **Warning**');
  // Nested callouts beyond the first level stay as written.
  assert.equal(md('> [!note] Outer\n> > [!info] Inner\n> > x'), '> **Outer**\n>\n> > [!info] Inner\n> > x');
});

test('%%comments%% are removed, inline and across lines', () => {
  assert.equal(md('a %%secret%% b\n%%\nhidden\nblock\n%%\nc'), 'a  b\nc');
  assert.equal(md('keep %%start\nhidden%% tail'), 'keep \n tail');
});

test('block ids are removed', () => {
  assert.equal(md('a line ^abc123\n\n- item ^x-1\n^solo'), 'a line\n\n- item\n');
});

test('fenced code is left untouched, mermaid included', () => {
  const src =
    'Text\n\n```ts\n[[Alpha]] ==x== %%c%% \\(y\\) ![[cat.png]] ^abc\n```\n\n~~~\n> [!note]\n~~~\n\n```mermaid\ngraph TD; A-->B\n```';
  const out = convert(src);
  assert.equal(out.markdown, src);
  assert.deepEqual(out.warnings, []);
  assert.deepEqual(out.resources, []);
});

test('inline code and math are left untouched', () => {
  const src = 'use `[[Alpha]]` and ``==x== `%%c%%` `` here; $a==b$ and $$[[x]]$$ cost $5 and $10';
  assert.equal(md(src), src);
});

test('front matter stays at the top as-is', () => {
  const src = '---\ntitle: My Paper\nauthor: [A, B]\nbibliography: refs.bib\n---\n# H\n\n[[Alpha]]';
  const out = md(src);
  assert.ok(out.startsWith('---\ntitle: My Paper\nauthor: [A, B]\nbibliography: refs.bib\n---\n# H'), out);
  assert.match(out, /\n\nAlpha$/);
});

test('LaTeX \\( \\) and \\[ \\] delimiters become dollars', () => {
  assert.equal(md('Inline \\(x\\) here and \\( a^2 \\).'), 'Inline $x$ here and $a^2$.');
  assert.equal(md('\\[\nc^2 = a^2 + b^2\n\\]'), '$$\nc^2 = a^2 + b^2\n$$');
  assert.equal(md('And \\[x\\] mid-line, but \\* stays'), 'And $$x$$ mid-line, but \\* stays');
  // Display math spanning lines is not touched inside.
  assert.equal(md('$$\na ==b== [[c]]\n$$'), '$$\na ==b== [[c]]\n$$');
});

test('a tag-only line is not turned into a heading', () => {
  const out = md('Para\n#tag #other/sub\n\n#solo');
  assert.equal(out, 'Para\n#tag #other/sub\n\n#solo');
  assert.ok(!out.split('\n').some((l) => /^#{1,6} /.test(l)));
});

test('blank lines are added where Pandoc needs them before a block', () => {
  assert.equal(md('Text\n# H\nPara\n- a\n- b\nMore\n> quote\nEnd\n```\ncode\n```'), 'Text\n\n# H\nPara\n\n- a\n- b\nMore\n\n> quote\nEnd\n\n```\ncode\n```');
});

test('standard markdown links and images are untouched; images are listed as resources', () => {
  const src = '[a](https://x.org) [b](Projects/Alpha.md) ![c](img/cat.png) ![d](https://x.org/y.png)';
  const out = convert(src);
  assert.equal(out.markdown, src);
  assert.deepEqual(out.resources, [path.join(ROOT, 'img/cat.png')]);
});
