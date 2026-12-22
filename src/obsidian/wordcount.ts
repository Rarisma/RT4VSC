// Word counts for a markdown note: the whole note, each heading's section, and any fragment (the
// selection). Prose only, the way a reader would count: front matter, code blocks, comments, math
// blocks, link targets and markup don't count. Pure text (no vscode, no DOM), so the Obsidian
// editor's webview and the extension host count the same way.

export interface Section {
  title: string;
  level: number;
  /** 0-based line of the heading. */
  line: number;
  /** Character range [from, to) of the section, heading included, up to the next heading of the
   * same or a higher level. */
  from: number;
  to: number;
  /** Words in the section, subsections included. */
  words: number;
}

export interface Analysis {
  /** The note's length, for sectionAt at the very end. */
  length: number;
  words: number;
  /** Characters of prose, spaces included (as Obsidian and Word report them). */
  chars: number;
  sections: Section[];
}

const WORD = /[\p{L}\p{N}]+(?:['’.\-][\p{L}\p{N}]+)*/gu;

/** The prose of a markdown fragment with markup removed (one line in, one line out). */
function proseLine(line: string): string {
  return (
    line
      // Comments and HTML.
      .replace(/%%.*?%%/g, ' ')
      .replace(/<!--.*?-->/g, ' ')
      .replace(/<\/?[a-z][^>]*>/gi, ' ')
      // Embeds and images vanish; links read as their text.
      .replace(/!\[\[[^\]]*\]\]/g, ' ')
      .replace(/!\[[^\]]*\]\([^)]*\)/g, ' ')
      .replace(/\[\[([^\]|]*)\|([^\]]*)\]\]/g, '$2')
      .replace(/\[\[([^\]]*)\]\]/g, (_, t: string) => t.split('#')[0].split('/').pop() || t.replace(/^#\^?/, ''))
      .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
      // Footnote refs, block ids, callout heads, inline math.
      .replace(/\[\^[^\]\s]+\]/g, ' ')
      .replace(/\s\^[\w-]+\s*$/, ' ')
      .replace(/\[![\w-]+\][+-]?/g, ' ')
      .replace(/\$\$.*?\$\$/g, ' ')
      .replace(/(^|[^\\$])\$(?=\S)(.+?)(?<=\S)\$(?!\d)/g, '$1 ')
      // Line markup: headings, quotes, list and task markers, table pipes.
      .replace(/^\s*(?:>\s*)+/, '')
      .replace(/^\s*#{1,6}\s+/, '')
      .replace(/^\s*(?:[-*+]|\d+[.)])\s+(?:\[.\]\s+)?/, '')
      .replace(/\|/g, ' ')
      // Emphasis, highlight, strike, code marks.
      .replace(/[*_~=`]+/g, (m) => (/^[_]+$/.test(m) ? m : ' '))
  );
}

/** Lines of a note that hold prose: not front matter, code blocks, multi-line math or comments. */
function proseLines(text: string, fromLine = 0): { line: number; text: string }[] {
  const lines = text.split('\n');
  const out: { line: number; text: string }[] = [];
  let i = 0;
  if (fromLine === 0 && lines[0] === '---') {
    const end = lines.findIndex((l, k) => k > 0 && (l === '---' || l === '...'));
    if (end > 0) i = end + 1;
  }
  let fence: string | null = null;
  let inMath = false;
  let inComment = false;
  for (; i < lines.length; i++) {
    const l = lines[i];
    if (fence) {
      if (l.trim().startsWith(fence)) fence = null;
      continue;
    }
    const f = /^\s*(?:>\s*)*(`{3,}|~{3,})/.exec(l);
    if (f) {
      fence = f[1];
      continue;
    }
    if (inComment) {
      if (l.includes('%%')) inComment = false;
      continue;
    }
    if (inMath) {
      if (/\$\$\s*$/.test(l) || l.trim() === '\\]') inMath = false;
      continue;
    }
    const t = l.trim().replace(/^(?:>\s*)+/, '');
    if (t === '$$' || t === '\\[' || (t.startsWith('$$') && !t.slice(2).includes('$$'))) {
      inMath = true;
      continue;
    }
    if ((l.match(/%%/g)?.length ?? 0) % 2 === 1) {
      inComment = true;
      out.push({ line: fromLine + i, text: proseLine(l.slice(0, l.indexOf('%%'))) });
      continue;
    }
    if (/^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?\s*$/.test(l)) continue; // table divider
    if (/^\s*(?:-{3,}|\*{3,}|_{3,})\s*$/.test(l)) continue; // rule
    out.push({ line: fromLine + i, text: proseLine(l) });
  }
  return out;
}

const countIn = (s: string) => s.match(WORD)?.length ?? 0;

/** Words in a fragment of markdown (e.g. the selection). */
export function countWords(md: string): number {
  return proseLines(md, 1).reduce((n, l) => n + countIn(l.text), 0);
}

/** The whole note: total words and characters, and every heading's section. */
export function analyse(text: string): Analysis {
  const lines = proseLines(text);
  const perLine = new Map<number, number>();
  let words = 0;
  let chars = 0;
  for (const l of lines) {
    const n = countIn(l.text);
    perLine.set(l.line, n);
    words += n;
    chars += l.text.replace(/\s+/g, ' ').trim().length;
  }
  // Headings (only on prose lines, so not in code blocks or front matter).
  const raw = text.split('\n');
  const starts: number[] = [];
  for (let i = 0, at = 0; i < raw.length; i++) {
    starts.push(at);
    at += raw[i].length + 1;
  }
  const heads: { line: number; level: number; title: string }[] = [];
  for (const l of lines) {
    const m = /^(#{1,6})\s+(.*?)\s*#*\s*$/.exec(raw[l.line]);
    if (m) heads.push({ line: l.line, level: m[1].length, title: proseLine(m[2]).replace(/\s+/g, ' ').trim() });
  }
  const sections: Section[] = heads.map((h, k) => {
    let end = raw.length;
    for (let j = k + 1; j < heads.length; j++) {
      if (heads[j].level <= h.level) {
        end = heads[j].line;
        break;
      }
    }
    let n = 0;
    for (let i = h.line; i < end; i++) n += perLine.get(i) ?? 0;
    return { title: h.title, level: h.level, line: h.line, from: starts[h.line], to: end < raw.length ? starts[end] : text.length, words: n };
  });
  return { length: text.length, words, chars, sections };
}

/** The innermost section holding `pos`, if any. */
export function sectionAt(a: Analysis, pos: number): Section | undefined {
  let best: Section | undefined;
  for (const s of a.sections) {
    // At the very end of the note, the sections still open there hold the cursor.
    const inside = s.from <= pos && (pos < s.to || (pos === s.to && s.to === a.length));
    if (inside && (!best || s.level > best.level)) best = s;
  }
  return best;
}
