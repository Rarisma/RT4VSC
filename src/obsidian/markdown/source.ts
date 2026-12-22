// Source-level passes that run before markdown-it: front-matter, %%comments%%, ^block-ids, and
// section extraction for `![[note#heading]]` embeds. Every pass keeps line numbers intact so
// task checkboxes can point back at the exact line in the file.
import { load } from 'js-yaml';

const FENCE = /^ {0,3}(`{3,}|~{3,})/;

export interface Prepared {
  body: string;
  properties?: Record<string, unknown>;
  propertiesError?: string;
}

export function prepare(src: string): Prepared {
  const fm = splitFrontmatter(src);
  return { ...fm, body: stripBlockIds(stripComments(fm.body)) };
}

/** Front-matter is replaced by blank lines rather than removed, to keep line numbers. */
export function splitFrontmatter(src: string): Prepared {
  const m = /^---[ \t]*\r?\n([\s\S]*?)\r?\n---[ \t]*(?:\r?\n|$)/.exec(src);
  if (!m) return { body: src };
  const blank = '\n'.repeat((m[0].match(/\n/g) ?? []).length);
  const body = blank + src.slice(m[0].length);
  try {
    const data = load(m[1]);
    if (data && typeof data === 'object' && !Array.isArray(data)) {
      return { body, properties: data as Record<string, unknown> };
    }
    return { body };
  } catch (e) {
    return { body, propertiesError: e instanceof Error ? e.message.split('\n')[0] : String(e) };
  }
}

/** Removes `%%comments%%` (inline or spanning lines) outside fenced code, keeping newlines. */
export function stripComments(src: string): string {
  if (!src.includes('%%')) return src;
  let out = '';
  let inComment = false;
  let fence: string | undefined;
  for (const line of src.split('\n')) {
    if (!inComment) {
      const f = FENCE.exec(line);
      if (fence) {
        if (f && f[1][0] === fence[0] && f[1].length >= fence.length && !line.trim().slice(f[1].length).trim()) fence = undefined;
        out += line + '\n';
        continue;
      }
      if (f) {
        fence = f[1];
        out += line + '\n';
        continue;
      }
    }
    let i = 0;
    let kept = '';
    while (i < line.length) {
      const j = line.indexOf('%%', i);
      if (j < 0) {
        if (!inComment) kept += line.slice(i);
        break;
      }
      if (!inComment) kept += line.slice(i, j);
      inComment = !inComment;
      i = j + 2;
    }
    out += kept + '\n';
  }
  return out.slice(0, -1);
}

/** Hides trailing ` ^block-id` markers outside fenced code. */
export function stripBlockIds(src: string): string {
  if (!src.includes('^')) return src;
  let fence: string | undefined;
  return src
    .split('\n')
    .map((line) => {
      const f = FENCE.exec(line);
      if (fence) {
        if (f && f[1][0] === fence[0] && f[1].length >= fence.length) fence = undefined;
        return line;
      }
      if (f) {
        fence = f[1];
        return line;
      }
      return line.replace(/(\S)\s+\^[A-Za-z0-9-]+\s*$/, '$1').replace(/^\s*\^[A-Za-z0-9-]+\s*$/, '');
    })
    .join('\n');
}

export const normalizeHeading = (s: string): string =>
  s.replace(/[#^|[\]]/g, ' ').replace(/\s+/g, ' ').trim().toLowerCase();

interface Heading {
  line: number;
  level: number;
  text: string;
}

export function headings(src: string): Heading[] {
  const out: Heading[] = [];
  let fence: string | undefined;
  src.split('\n').forEach((line, i) => {
    const f = FENCE.exec(line);
    if (fence) {
      if (f && f[1][0] === fence[0] && f[1].length >= fence.length) fence = undefined;
      return;
    }
    if (f) {
      fence = f[1];
      return;
    }
    const h = /^ {0,3}(#{1,6})[ \t]+(.*?)(?:[ \t]+#+)?[ \t]*$/.exec(line);
    if (h) out.push({ line: i, level: h[1].length, text: h[2] });
  });
  return out;
}

export interface Section {
  text: string;
  /** Line in the full source where `text` starts. */
  startLine: number;
}

/**
 * The part of a note a `#subpath` points at: a heading (`#A#B` means B under A) runs until the
 * next heading of the same or higher level; a block (`#^id`) is its paragraph or list item.
 * Returns undefined when the subpath doesn't exist.
 */
export function extractSection(src: string, subpath: string): Section | undefined {
  const lines = src.split('\n');
  const sub = subpath.replace(/^#/, '');
  if (sub.startsWith('^')) {
    const id = sub.slice(1);
    const marker = new RegExp(`(^|\\s)\\^${id.replace(/[-]/g, '\\-')}\\s*$`);
    const at = lines.findIndex((l) => marker.test(l));
    if (at < 0) return undefined;
    if (/^\s*\^/.test(lines[at]) && at > 0) {
      // Marker on its own line refers to the block above it.
      let start = at - 1;
      while (start > 0 && lines[start - 1].trim() !== '') start--;
      return { text: lines.slice(start, at).join('\n'), startLine: start };
    }
    if (/^\s*([-*+]|\d+[.)])\s/.test(lines[at])) return { text: lines[at].replace(/^\s+/, ''), startLine: at };
    let start = at;
    while (start > 0 && lines[start - 1].trim() !== '') start--;
    return { text: lines.slice(start, at + 1).join('\n'), startLine: start };
  }
  const parts = sub.split('#').map(normalizeHeading).filter(Boolean);
  if (parts.length === 0) return { text: src, startLine: 0 };
  const hs = headings(src);
  let from = 0;
  let found: Heading | undefined;
  for (const part of parts) {
    found = hs.find((h) => h.line >= from && normalizeHeading(h.text) === part);
    if (!found) return undefined;
    from = found.line + 1;
  }
  const h = found!;
  const next = hs.find((x) => x.line > h.line && x.level <= h.level);
  const end = next ? next.line : lines.length;
  return { text: lines.slice(h.line, end).join('\n').replace(/\s+$/, ''), startLine: h.line };
}
