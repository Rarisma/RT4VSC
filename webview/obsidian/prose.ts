// The prose in a note, block by block, as plain text a grammar checker (or a word counter) can
// read: markup is dropped, links read as their text, and code, math and the like are kept as
// neutral stand-ins so sentences stay whole. Each block remembers where its text came from, so
// offsets into the plain text map back to the note.
import { EditorState } from '@codemirror/state';
import { syntaxTree } from '@codemirror/language';
import { SyntaxNodeRef } from '@lezer/common';
import { parseWikiTarget } from './syntax';

/** A piece of a block's plain text and the part of the note it stands for. When `text` is as long
 * as the source it maps character for character; otherwise it stands for the whole range. */
export interface Seg {
  from: number;
  to: number;
  text: string;
}

export interface ProseBlock {
  /** The block's range in the note. */
  from: number;
  to: number;
  /** The plain text sent to the checker. */
  text: string;
  segs: Seg[];
  /** Plain-text offset where each seg starts. */
  starts: number[];
  /** Note ranges that aren't really prose (code, math, link targets): findings there are dropped. */
  muted: [number, number][];
}

/** Blocks that hold prose. Everything else (code, tables, HTML, math blocks) is skipped. */
const PROSE_BLOCK = /^(Paragraph|ATXHeading[1-6]|SetextHeading[12])$/;
const NOT_PROSE = new Set(['FencedCode', 'CodeBlock', 'Table', 'HTMLBlock', 'CommentBlock', 'LinkReference']);

/** Markup that isn't part of the sentence at all. */
const DROP = new Set([
  'EmphasisMark',
  'HeaderMark',
  'QuoteMark',
  'ListMark',
  'TaskMarker',
  'StrikethroughMark',
  'HighlightMark',
  'CodeMark',
  'LinkTitle',
  'LinkLabel',
  'ObsidianComment',
  'Comment',
  'HTMLTag',
  'Image',
  'Embed',
  'DisplayMath',
]);

/** Text kept so the sentence reads on, but not checked. */
const MUTE = new Set(['Tag', 'Autolink']);

/** Line-level markup the parser doesn't mark: a callout's `[!type]` and footnote references. */
const CALLOUT_HEAD = /^\[![\w-]+\][+-]?[ \t]*/;
const FOOTNOTE_REF = /\[\^[^\]\s]+\]/g;
const BLOCK_ID = /[ \t]+\^[\w-]+[ \t]*$/;

interface Edit {
  from: number;
  to: number;
  /** Replacement text; undefined drops the range. */
  text?: string;
  mute?: boolean;
}

/** The front matter's end in the note (0 when there's none). */
function frontMatterEnd(state: EditorState): number {
  const doc = state.doc;
  if (doc.lines < 2 || doc.line(1).text !== '---') return 0;
  for (let i = 2; i <= doc.lines; i++) {
    const t = doc.line(i).text;
    if (t === '---' || t === '...') return doc.line(i).to;
  }
  return 0;
}

/** The prose blocks overlapping [from, to). */
export function proseBlocks(state: EditorState, from = 0, to = state.doc.length): ProseBlock[] {
  const out: ProseBlock[] = [];
  const fm = frontMatterEnd(state);
  syntaxTree(state).iterate({
    from,
    to,
    enter: (n) => {
      if (NOT_PROSE.has(n.name)) return false;
      if (!PROSE_BLOCK.test(n.name)) return undefined;
      if (n.from < fm) return false;
      const block = buildBlock(state, n);
      if (block) out.push(block);
      return false;
    },
  });
  return out;
}

function buildBlock(state: EditorState, node: SyntaxNodeRef): ProseBlock | null {
  const doc = state.doc;
  const { from, to } = node;
  const edits: Edit[] = [];

  node.node.toTree().iterate({
    enter: (c) => {
      if (c.from === 0 && c.to === to - from && c.name === node.name) return undefined;
      const a = from + c.from;
      const b = from + c.to;
      if (DROP.has(c.name)) {
        edits.push({ from: a, to: b });
        return false;
      }
      if (MUTE.has(c.name)) {
        edits.push({ from: a, to: b, mute: true, text: doc.sliceString(a, b) });
        return false;
      }
      if (c.name === 'InlineCode') {
        edits.push({ from: a, to: b, text: doc.sliceString(a, b).replace(/^`+|`+$/g, ''), mute: true });
        return false;
      }
      if (c.name === 'InlineMath') {
        // "X" keeps "the value $x$ is" a sentence without feeding LaTeX to the checker.
        edits.push({ from: a, to: b, text: 'X', mute: true });
        return false;
      }
      if (c.name === 'WikiLink') {
        const t = parseWikiTarget(doc.sliceString(a + 2, b - 2));
        const shown = t.alias ?? (t.path ? t.path.split('/').pop()! : t.sub.replace(/^\^/, ''));
        edits.push({ from: a, to: b, text: shown, mute: true });
        return false;
      }
      if (c.name === 'Escape') {
        edits.push({ from: a, to: a + 1 }); // keep the escaped character, drop the backslash
        return false;
      }
      if (c.name === 'Link') {
        // [text](url "title"): keep the text, drop the brackets and the target.
        const inner = c.node;
        let close = -1;
        for (let ch = inner.firstChild; ch; ch = ch.nextSibling) {
          if (ch.name === 'LinkMark' && doc.sliceString(from + ch.from, from + ch.to) === ']') {
            close = from + ch.from;
            break;
          }
        }
        if (close < 0) return undefined;
        edits.push({ from: a, to: a + 1 });
        edits.push({ from: close, to: b });
        return undefined; // the link text may hold emphasis etc.
      }
      if (c.name === 'URL') {
        edits.push({ from: a, to: b, mute: true, text: doc.sliceString(a, b) });
        return false;
      }
      return undefined;
    },
  });

  // Line structure: callout heads, footnote refs, block ids, and the indentation of continuation
  // lines (a line break reads as a space).
  const first = doc.lineAt(from);
  const head = CALLOUT_HEAD.exec(doc.sliceString(from, first.to));
  if (head) {
    // A callout's title line: drop the `[!type]` (the parser saw a link there).
    for (let i = edits.length - 1; i >= 0; i--) if (edits[i].from >= from && edits[i].to <= from + head[0].length) edits.splice(i, 1);
    edits.push({ from, to: from + head[0].length });
  }
  for (let ln = first.number; ln <= doc.lineAt(to).number; ln++) {
    const line = doc.line(ln);
    const lo = Math.max(line.from, from);
    const hi = Math.min(line.to, to);
    const text = doc.sliceString(lo, hi);
    for (const m of text.matchAll(FOOTNOTE_REF)) edits.push({ from: lo + m.index!, to: lo + m.index! + m[0].length });
    const id = BLOCK_ID.exec(text);
    if (id) edits.push({ from: lo + id.index, to: hi });
    if (ln > first.number) {
      const indent = /^[ \t]*/.exec(text)![0].length;
      edits.push({ from: line.from - 1, to: line.from + indent, text: ' ' });
    }
  }

  // Outer edits win over ones nested in them; then walk the block and cut the plain text.
  edits.sort((x, y) => x.from - y.from || y.to - x.to);
  const segs: Seg[] = [];
  const muted: [number, number][] = [];
  let pos = from;
  const keep = (a: number, b: number) => {
    if (b > a) segs.push({ from: a, to: b, text: doc.sliceString(a, b) });
  };
  for (const e of edits) {
    if (e.from < pos) {
      if (e.to <= pos) continue; // inside one already applied
      e.from = pos; // overlaps the previous edit's tail (e.g. a dropped mark after a line break)
      if (e.text !== undefined && e.text !== ' ') continue;
    }
    keep(pos, e.from);
    if (e.text) segs.push({ from: e.from, to: e.to, text: e.text });
    if (e.mute) muted.push([e.from, e.to]);
    pos = Math.max(pos, e.to);
  }
  keep(pos, to);

  // Collapse runs of whitespace the edits left behind (a dropped comment between two spaces), and
  // drop leading space (after a heading's #, a list marker).
  const starts: number[] = [];
  const kept: Seg[] = [];
  let text = '';
  for (const s of segs) {
    if ((text === '' || /\s$/.test(text)) && /^\s/.test(s.text)) {
      const cut = /^\s+/.exec(s.text)![0].length;
      if (s.text.length === s.to - s.from) s.from += cut;
      s.text = s.text.slice(cut);
      if (!s.text) continue;
    }
    starts.push(text.length);
    kept.push(s);
    text += s.text;
  }
  if (!text.trim()) return null;
  return { from, to, text, segs: kept, starts, muted };
}

/** The note range for plain-text range [start, end) of a block, or null if it's out of range. */
export function toNote(block: ProseBlock, start: number, end: number): { from: number; to: number } | null {
  if (start < 0 || end > block.text.length || end < start) return null;
  const at = (i: number) => {
    let lo = 0;
    let hi = block.starts.length - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >> 1;
      if (block.starts[mid] <= i) lo = mid;
      else hi = mid - 1;
    }
    return lo;
  };
  const a = at(start);
  const sa = block.segs[a];
  const exactA = sa.text.length === sa.to - sa.from;
  const from = exactA ? sa.from + (start - block.starts[a]) : sa.from;
  if (end === start) return { from, to: from };
  const b = at(end - 1);
  const sb = block.segs[b];
  const exactB = sb.text.length === sb.to - sb.from;
  const to = exactB ? sb.from + (end - 1 - block.starts[b]) + 1 : sb.to;
  return { from, to };
}

/** Whether [from, to) touches text that isn't checked (code, math, links, tags). */
export function isMuted(block: ProseBlock, from: number, to: number): boolean {
  return block.muted.some(([a, b]) => from < b && to > a);
}
