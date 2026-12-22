// Obsidian-flavoured markdown -> Pandoc markdown, for exporting a note to DOCX / ODT / LaTeX / PDF.
// Pure Node (no vscode import) so the unit tests can load it directly; the caller runs pandoc.
//
// Choices for cases Obsidian and Pandoc disagree on:
//  - `[[Note]]` -> `Note`; `[[Note|alias]]` -> `alias`; `[[Note#Heading]]` -> `Note > Heading`
//    (Obsidian's own display text); `[[Note#A#B]]` -> `Note > A > B`; `[[#Heading]]` -> `Heading`;
//    `[[Note#^block]]` -> `Note` (a block id means nothing to a reader). No links are emitted, so
//    the document never points at .md files.
//  - `![[img.png|300]]` -> width, `|300x200` -> width and height, any other `|text` -> alt text.
//  - Embedded notes are inlined as blocks (with blank lines around them). Inside a blockquote or a
//    list item the inlined lines carry the same `>` / indent prefix.
//  - Callouts become a plain blockquote whose first paragraph is `**Title**`; `**` inside the
//    title is dropped so the bold doesn't nest. Only the outermost callout level is rewritten.
//  - Pandoc needs a blank line before a heading, list, fence or blockquote that follows a
//    paragraph line (Obsidian doesn't), so one is inserted there.
//  - Nothing inside fenced code, inline code or math is touched. `\(..\)` / `\[..\]` become
//    `$..$` / `$$..$$`, as in Obsidian's reader, so `\[` is never a literal bracket.
//  - Standard markdown links and images are left as written; images are still resolved (when
//    possible) and listed in `resources`.
import * as path from 'path';
import { parseWikiTarget } from './markdown/plugins';
import { extractSection, splitFrontmatter, stripBlockIds } from './markdown/source';
import { IMAGE_EXT, extOf, isMarkdownFile, noteName } from './vault';

export interface ExportHost {
  /** Obsidian link resolution: returns absolute path or undefined. Use Vault.resolve(link, fromFile). */
  resolve(link: string, from: string): string | undefined;
  /** Reads a note's text (undefined if missing). */
  read(file: string): string | undefined;
}

export interface Converted {
  /** Pandoc-flavoured markdown (keep the YAML front matter at the top if the note has one). */
  markdown: string;
  /** Absolute paths of images/files referenced, so the caller can pass --resource-path. */
  resources: string[];
  /** Human-readable problems (unresolved links/embeds, embed cycles). */
  warnings: string[];
}

// Same pattern as splitFrontmatter in markdown/source.ts; here the raw block is kept.
const FRONTMATTER = /^---[ \t]*\n[\s\S]*?\n---[ \t]*(?:\n|$)/;
// Fences may sit inside blockquotes/callouts and list items.
const FENCE = /^((?:[ \t]*>)*)[ \t]*(`{3,}|~{3,})(.*)$/;
const MAX_DEPTH = 20;
// Placeholders for spans later passes must not touch (code, math, inlined embeds).
const PH_OPEN = '';
const PH_CLOSE = '';
const PH = /(\d+)/g;

interface Ctx {
  host: ExportHost;
  resources: Set<string>;
  warnings: string[];
}

interface LineState {
  /** Inside a `%% ... %%` comment that spans lines. */
  comment: boolean;
  /** Closing delimiter of a display-math block that spans lines (`$$` or `\]`). */
  math?: string;
}

export function toPandocMarkdown(src: string, file: string, host: ExportHost): Converted {
  const ctx: Ctx = { host, resources: new Set(), warnings: [] };
  const text = src.replace(/\r\n?/g, '\n');
  const fm = FRONTMATTER.exec(text);
  const head = fm ? fm[0].replace(/\n?$/, '\n') : '';
  const body = convert(fm ? text.slice(fm[0].length) : text, file, ctx, [key(file, '')]);
  return {
    markdown: head + body,
    resources: [...ctx.resources],
    warnings: [...new Set(ctx.warnings)],
  };
}

const key = (file: string, sub: string): string => `${file}#${sub.toLowerCase()}`;
const where = (file: string): string => path.basename(file);
const posix = (p: string): string => p.split(path.sep).join('/');

function convert(src: string, file: string, ctx: Ctx, stack: string[]): string {
  const out: string[] = [];
  const st: LineState = { comment: false };
  let fence: string | undefined;
  let afterCalloutTitle = false;
  // Set after an inlined embed's closing blank line, so a blank line in the source doesn't double it.
  let padded = false;

  for (const raw of src.replace(/\r\n?/g, '\n').split('\n')) {
    if (padded && !fence && out[out.length - 1] === raw.trimEnd()) {
      padded = false;
      continue;
    }
    padded = false;
    if (fence) {
      const f = FENCE.exec(raw);
      if (f && f[2][0] === fence[0] && f[2].length >= fence.length && !f[3].trim()) fence = undefined;
      out.push(raw);
      continue;
    }
    if (!st.comment && !st.math) {
      const f = FENCE.exec(raw);
      if (f && !(f[2][0] === '`' && f[3].includes('`'))) {
        fence = f[2];
        blankBefore(out, raw, afterCalloutTitle);
        afterCalloutTitle = false;
        out.push(raw);
        continue;
      }
    }

    const wasComment = st.comment;
    const saved: string[] = [];
    let text = scan(raw, st, saved);
    // A line that was only a comment disappears; keep real blank lines.
    if (!text.trim() && raw.trim() && (wasComment || raw.includes('%%'))) continue;

    text = stripBlockIds(text);
    const { lead, cont, list, rest } = prefixOf(text);
    const blank = cont.trimEnd();
    const indent = (block: string): string[] => block.split('\n').map((l) => (l.trim() ? cont + l : blank));
    const lone = /^!\[\[([^\]\n]+)\]\][ \t]*$/.exec(rest);
    const loneEmbed = lone ? embedOf(lone[1], file, ctx, stack) : undefined;
    if (loneEmbed?.block) {
      // The embed is the whole line: its content replaces the line. In a list item the first
      // line goes after the marker; elsewhere the block gets blank lines around it.
      const lines = indent(loneEmbed.block);
      const block = list ? [lead + lines[0].slice(cont.length), ...lines.slice(1)] : [blank, ...lines, blank];
      if (!list && (out.length === 0 || out[out.length - 1] === blank)) block.shift();
      padded = !list;
      for (const line of block) {
        blankBefore(out, line, afterCalloutTitle);
        afterCalloutTitle = false;
        out.push(line.replace(PH, (_m, i: string) => saved[Number(i)]));
      }
      continue;
    }
    if (loneEmbed) text = lead + loneEmbed.inline;
    text = text.replace(/(!?)\[\[([^\]\n]+?)\]\]/g, (_m, bang: string, inner: string) => {
      if (!bang) return linkText(inner, file, ctx);
      const embed = embedOf(inner, file, ctx, stack);
      if (!embed.block) return embed.inline;
      // Mid-line: break the line around the block, as Obsidian renders it.
      return protect(saved, ['', blank, ...indent(embed.block), blank, cont].join('\n'));
    });
    text = text.replace(/==([^=\s](?:[^=\n]*?[^=\s])?)==/g, '[$1]{.mark}');
    collectImages(text, file, ctx);

    const callout = /^([ \t]{0,3}>[ \t]?)\[!([^\]\s]+)\][+-]?[ \t]*(.*)$/.exec(text);
    if (callout) {
      const title = callout[3].replace(/\*\*/g, '').trim() || capitalise(callout[2]);
      text = `> **${title}**`;
    }

    const restored = text.replace(PH, (_m, i: string) => saved[Number(i)]);
    for (const line of restored.split('\n')) {
      blankBefore(out, line, afterCalloutTitle);
      afterCalloutTitle = false;
      out.push(line);
    }
    afterCalloutTitle = !!callout;
  }
  return out.join('\n');
}

function protect(saved: string[], s: string): string {
  saved.push(s);
  return `${PH_OPEN}${saved.length - 1}${PH_CLOSE}`;
}

/**
 * Walks one line, swapping code spans and math for placeholders (with `\(..\)` / `\[..\]`
 * rewritten to dollars) and dropping `%%comments%%`. Carries open comments and multi-line
 * display math over to the next line through `st`.
 */
function scan(line: string, st: LineState, saved: string[]): string {
  let i = 0;
  let out = '';
  if (st.math) {
    const j = line.indexOf(st.math);
    if (j < 0) return protect(saved, line);
    out += protect(saved, line.slice(0, j) + '$$');
    i = j + st.math.length;
    st.math = undefined;
  }
  while (i < line.length) {
    if (st.comment) {
      const j = line.indexOf('%%', i);
      if (j < 0) return out;
      st.comment = false;
      i = j + 2;
      continue;
    }
    const c = line[i];
    if (c === '`') {
      const run = /^`+/.exec(line.slice(i))![0];
      const close = findRun(line, i + run.length, run.length);
      if (close < 0) {
        out += run;
        i += run.length;
      } else {
        out += protect(saved, line.slice(i, close + run.length));
        i = close + run.length;
      }
      continue;
    }
    if (c === '\\') {
      const n = line[i + 1];
      if (n === '(' || n === '[') {
        const closer = n === '(' ? '\\)' : '\\]';
        const j = line.indexOf(closer, i + 2);
        const inner = j < 0 ? line.slice(i + 2) : line.slice(i + 2, j);
        if (n === '(' && j >= 0 && inner.trim()) {
          out += protect(saved, `$${inner.trim()}$`);
          i = j + 2;
          continue;
        }
        if (n === '[' && j >= 0) {
          out += protect(saved, `$$${inner}$$`);
          i = j + 2;
          continue;
        }
        // An unclosed `\[` opens a multi-line display block only at the start or end of a line,
        // so a stray escaped bracket mid-sentence can't swallow the rest of the note.
        if (n === '[' && (!line.slice(0, i).replace(/[ \t>]/g, '') || !inner.trim())) {
          out += protect(saved, `$$${inner}`);
          st.math = closer;
          return out;
        }
      }
      out += line.slice(i, i + 2);
      i += 2;
      continue;
    }
    if (c === '$') {
      if (line[i + 1] === '$') {
        const j = line.indexOf('$$', i + 2);
        if (j < 0) {
          out += protect(saved, line.slice(i));
          st.math = '$$';
          return out;
        }
        out += protect(saved, line.slice(i, j + 2));
        i = j + 2;
        continue;
      }
      const j = inlineMathEnd(line, i);
      if (j > 0) {
        out += protect(saved, line.slice(i, j + 1));
        i = j + 1;
        continue;
      }
      out += c;
      i++;
      continue;
    }
    if (c === '%' && line[i + 1] === '%') {
      st.comment = true;
      i += 2;
      continue;
    }
    out += c;
    i++;
  }
  return out;
}

/** Index of a backtick run of exactly `len` at or after `from`, or -1. */
function findRun(line: string, from: number, len: number): number {
  const re = /`+/g;
  re.lastIndex = from;
  for (let m = re.exec(line); m; m = re.exec(line)) if (m[0].length === len) return m.index;
  return -1;
}

/** Pandoc's rule: `$` + non-space ... non-space + `$` not followed by a digit. */
function inlineMathEnd(line: string, open: number): number {
  if (!line[open + 1] || /\s/.test(line[open + 1])) return -1;
  for (let j = open + 1; j < line.length; j++) {
    if (line[j] === '\\') {
      j++;
      continue;
    }
    if (line[j] === '$' && !/\s/.test(line[j - 1]) && !/\d/.test(line[j + 1] ?? '')) return j;
  }
  return -1;
}

/** Splits off the blockquote markers and list marker; `cont` is the prefix for continuation lines. */
function prefixOf(line: string): { lead: string; cont: string; list: boolean; rest: string } {
  const m = /^((?:[ \t]{0,3}>[ \t]?)*)([ \t]*(?:[-*+]|\d+[.)])[ \t]+(?:\[.\][ \t]+)?)?/.exec(line)!;
  const quote = m[1].replace(/[ \t]*$/, m[1] ? ' ' : '');
  return {
    lead: m[0],
    cont: quote + ' '.repeat(m[2]?.length ?? 0),
    list: !!m[2],
    rest: line.slice(m[0].length),
  };
}

function linkText(inner: string, file: string, ctx: Ctx): string {
  const t = parseWikiTarget(inner, false);
  if (t.path && !ctx.host.resolve(t.path, file)) ctx.warnings.push(`${where(file)}: unresolved link [[${t.path}]]`);
  if (t.alias) return t.alias;
  const name = t.path ? displayName(t.path) : '';
  const parts = t.sub.startsWith('^') ? [] : t.sub.split('#').map((s) => s.trim()).filter(Boolean);
  return [name, ...parts].filter(Boolean).join(' > ') || inner;
}

const displayName = (link: string): string => noteName(link.replace(/\\/g, '/'));

interface Embed {
  inline: string;
  block?: string;
}

function embedOf(inner: string, file: string, ctx: Ctx, stack: string[]): Embed {
  const t = parseWikiTarget(inner, true);
  const name = t.path ? path.basename(t.path.replace(/\\/g, '/')) : displayName(file);
  const target = ctx.host.resolve(t.path, file);
  if (!target) {
    ctx.warnings.push(`${where(file)}: unresolved embed ![[${inner.replace(/\\\|/g, '|')}]]`);
    return { inline: t.alias && !IMAGE_EXT.has(extOf(t.path)) ? t.alias : name };
  }
  if (IMAGE_EXT.has(extOf(target))) {
    ctx.resources.add(target);
    return { inline: imageMarkdown(target, t.alias) };
  }
  if (!isMarkdownFile(target)) {
    ctx.resources.add(target);
    ctx.warnings.push(`${where(file)}: ${path.basename(target)} can't be embedded in an export; left as its name`);
    return { inline: t.alias ?? path.basename(target) };
  }
  const k = key(target, t.sub);
  // Keyed on file + subpath, so a note may embed another section of itself.
  if (stack.includes(k)) {
    ctx.warnings.push(`${where(file)}: embed cycle at ![[${inner}]] (${[...stack, k].map(stackName).join(' -> ')})`);
    return { inline: '' };
  }
  if (stack.length >= MAX_DEPTH) {
    ctx.warnings.push(`${where(file)}: embeds nested too deeply at ![[${inner}]]`);
    return { inline: '' };
  }
  const text = ctx.host.read(target);
  if (text === undefined) {
    ctx.warnings.push(`${where(file)}: couldn't read ${path.basename(target)}`);
    return { inline: name };
  }
  let content = splitFrontmatter(text).body;
  if (t.sub) {
    const section = extractSection(content, t.sub);
    if (!section) {
      ctx.warnings.push(`${where(file)}: ![[${t.path}#${t.sub}]] not found in ${path.basename(target)}`);
      return { inline: `${noteName(target)} > ${t.sub.replace(/^\^/, '')}` };
    }
    content = section.text;
  }
  const block = convert(content, target, ctx, [...stack, k])
    .replace(/^(?:[ \t]*\n)+/, '')
    .replace(/(?:\n[ \t]*)+$/, '');
  return block ? { inline: '', block } : { inline: '' };
}

const stackName = (k: string): string => {
  const hash = k.lastIndexOf('#');
  const sub = k.slice(hash + 1);
  return noteName(k.slice(0, hash)) + (sub ? `#${sub}` : '');
};

function imageMarkdown(abs: string, alias: string | undefined): string {
  let alt = '';
  const attrs: string[] = [];
  for (const part of (alias ?? '').split('|').map((s) => s.trim()).filter(Boolean)) {
    const size = /^(\d+)(?:x(\d+))?$/.exec(part);
    if (size) {
      attrs.push(`width=${size[1]}px`);
      if (size[2]) attrs.push(`height=${size[2]}px`);
    } else {
      alt = part.replace(/([[\]])/g, '\\$1');
    }
  }
  return `![${alt}](<${posix(abs)}>)${attrs.length ? `{${attrs.join(' ')}}` : ''}`;
}

/** Standard `![alt](path)` images stay as written but still count as resources. */
function collectImages(text: string, file: string, ctx: Ctx): void {
  const re = /!\[[^\]\n]*\]\(\s*(?:<([^>\n]+)>|([^)\s]+))/g;
  for (let m = re.exec(text); m; m = re.exec(text)) {
    const target = m[1] ?? m[2];
    if (/^[a-z][a-z0-9+.-]*:/i.test(target) && !/^[a-z]:[\\/]/i.test(target)) continue;
    const abs = path.isAbsolute(target) ? path.normalize(target) : ctx.host.resolve(target, file);
    if (abs) ctx.resources.add(abs);
  }
}

const capitalise = (s: string): string => s.charAt(0).toUpperCase() + s.slice(1).toLowerCase();

const quoteDepth = (line: string): { depth: number; content: string } => {
  const m = /^((?:[ \t]{0,3}>[ \t]?)*)(.*)$/.exec(line)!;
  return { depth: (m[1].match(/>/g) ?? []).length, content: m[2] };
};

const isListStart = (s: string): boolean => /^[ \t]{0,3}(?:[-*+]|1[.)])[ \t]+\S/.test(s);
const isHeading = (s: string): boolean => /^[ \t]{0,3}#{1,6}(?:[ \t]|$)/.test(s);
const isFence = (s: string): boolean => /^[ \t]{0,3}(?:`{3,}|~{3,})/.test(s);

/** A line that Pandoc would continue as a paragraph if the next block isn't separated by a blank. */
function isParagraphLine(content: string): boolean {
  return (
    !!content.trim() &&
    !isHeading(content) &&
    !/^[ \t]*(?:[-*+]|\d+[.)])(?:[ \t]|$)/.test(content) &&
    !isFence(content) &&
    !/^[ \t]*\|/.test(content) &&
    !/^(?: {2,}|\t)/.test(content) &&
    !/^[ \t]{0,3}(?:-{3,}|={3,}|\*{3,}|_{3,})[ \t]*$/.test(content)
  );
}

/** Inserts the blank line Pandoc needs before a heading, list, fence or blockquote after a paragraph. */
function blankBefore(out: string[], line: string, afterCalloutTitle: boolean): void {
  if (out.length === 0) return;
  const prev = quoteDepth(out[out.length - 1]);
  const cur = quoteDepth(line);
  if (afterCalloutTitle) {
    if (cur.depth >= 1 && cur.content.trim()) out.push('>');
    return;
  }
  if (!isParagraphLine(prev.content)) return;
  if (cur.depth > prev.depth) {
    out.push('>'.repeat(prev.depth));
    return;
  }
  if (isHeading(cur.content) || isListStart(cur.content) || isFence(cur.content)) {
    out.push('>'.repeat(Math.min(prev.depth, cur.depth)));
  }
}
