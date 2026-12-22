// Obsidian's markdown additions for the Lezer markdown parser that CodeMirror uses: [[wikilinks]],
// ![[embeds]], ==highlights==, #tags, %%comments%% and $math$. Live Preview decorates these nodes.
import { tags as t } from '@lezer/highlight';
import type { DelimiterType, InlineContext, MarkdownConfig } from '@lezer/markdown';

const PUNCT = /[!-/:-@[-`{-~¡‐-‧‰-⁞　-〿]/;
const SPACE = /\s|^$/;

const HighlightDelim: DelimiterType = { resolve: 'Highlight', mark: 'HighlightMark' };

/** Index of `close` in the inline text after `from`, not crossing a blank line; -1 if none. */
function findClose(cx: InlineContext, from: number, close: string, allowNewline: boolean): number {
  const text = cx.slice(from, cx.end);
  let i = 0;
  for (;;) {
    i = text.indexOf(close, i);
    if (i < 0) return -1;
    if (text[i - 1] !== '\\') break;
    i += close.length;
  }
  if (!allowNewline && text.slice(0, i).includes('\n')) return -1;
  return from + i;
}

export const obsidianSyntax: MarkdownConfig = {
  defineNodes: [
    { name: 'WikiLink', style: t.link },
    { name: 'Embed', style: t.link },
    { name: 'WikiLinkMark', style: t.processingInstruction },
    { name: 'Highlight' },
    { name: 'HighlightMark', style: t.processingInstruction },
    { name: 'Tag', style: t.labelName },
    { name: 'ObsidianComment', style: t.comment },
    { name: 'InlineMath', style: t.special(t.string) },
    { name: 'DisplayMath', style: t.special(t.string) },
  ],
  // Obsidian's editor doesn't treat indented lines as code blocks (people indent with tabs).
  remove: ['IndentedCode'],
  parseInline: [
    {
      name: 'ObsidianComment',
      before: 'Escape',
      parse(cx, next, pos) {
        if (next !== 37 /* % */ || cx.char(pos + 1) !== 37) return -1;
        const close = findClose(cx, pos + 2, '%%', true);
        const end = close < 0 ? cx.end : close + 2; // An unclosed %% hides the rest, as in Obsidian.
        return cx.addElement(cx.elt('ObsidianComment', pos, end));
      },
    },
    {
      name: 'Embed',
      before: 'Image',
      parse(cx, next, pos) {
        if (next !== 33 /* ! */ || cx.char(pos + 1) !== 91 || cx.char(pos + 2) !== 91) return -1;
        const close = findClose(cx, pos + 3, ']]', false);
        if (close < 0 || close === pos + 3) return -1;
        return cx.addElement(
          cx.elt('Embed', pos, close + 2, [cx.elt('WikiLinkMark', pos, pos + 3), cx.elt('WikiLinkMark', close, close + 2)]),
        );
      },
    },
    {
      name: 'WikiLink',
      before: 'Link',
      parse(cx, next, pos) {
        if (next !== 91 /* [ */ || cx.char(pos + 1) !== 91) return -1;
        const close = findClose(cx, pos + 2, ']]', false);
        if (close < 0 || close === pos + 2) return -1;
        return cx.addElement(
          cx.elt('WikiLink', pos, close + 2, [cx.elt('WikiLinkMark', pos, pos + 2), cx.elt('WikiLinkMark', close, close + 2)]),
        );
      },
    },
    {
      name: 'Math',
      before: 'Escape',
      parse(cx, next, pos) {
        // LaTeX delimiters, as pasted from papers and LLMs: \( inline \) and \[ display \].
        if (next === 92 /* \ */) {
          const open = cx.char(pos + 1);
          if (open !== 40 /* ( */ && open !== 91 /* [ */) return -1;
          const close = findClose(cx, pos + 2, open === 40 ? '\\)' : '\\]', true);
          if (close < 0 || close === pos + 2) return -1;
          return cx.addElement(cx.elt(open === 40 ? 'InlineMath' : 'DisplayMath', pos, close + 2));
        }
        if (next !== 36 /* $ */) return -1;
        if (cx.char(pos + 1) === 36) {
          const close = findClose(cx, pos + 2, '$$', true);
          if (close < 0) return -1;
          return cx.addElement(cx.elt('DisplayMath', pos, close + 2));
        }
        // Pandoc rules: no space just inside the dollars, and no digit right after the closing one.
        const first = cx.slice(pos + 1, pos + 2);
        if (!first || /\s/.test(first)) return -1;
        let from = pos + 1;
        for (;;) {
          const close = findClose(cx, from, '$', false);
          if (close < 0) return -1;
          if (/\s/.test(cx.slice(close - 1, close)) || /\d/.test(cx.slice(close + 1, close + 2))) {
            from = close + 1;
            continue;
          }
          return cx.addElement(cx.elt('InlineMath', pos, close + 1));
        }
      },
    },
    {
      name: 'Highlight',
      after: 'Emphasis',
      parse(cx, next, pos) {
        if (next !== 61 /* = */ || cx.char(pos + 1) !== 61 || cx.char(pos + 2) === 61) return -1;
        const before = cx.slice(pos - 1, pos);
        const after = cx.slice(pos + 2, pos + 3);
        const sBefore = SPACE.test(before);
        const sAfter = SPACE.test(after);
        const pBefore = PUNCT.test(before);
        const pAfter = PUNCT.test(after);
        return cx.addDelimiter(
          HighlightDelim,
          pos,
          pos + 2,
          !sAfter && (!pAfter || sBefore || pBefore),
          !sBefore && (!pBefore || sAfter || pAfter),
        );
      },
    },
    {
      name: 'Tag',
      parse(cx, next, pos) {
        if (next !== 35 /* # */) return -1;
        if (pos > 0 && !/\s/.test(cx.slice(pos - 1, pos)) && pos !== cx.offset) return -1;
        const m = /^#([^\s#!@$%^&*(),.?":{}|<>[\]`'+=;\\~]+)/.exec(cx.slice(pos, Math.min(cx.end, pos + 200)));
        if (!m || /^\d+$/.test(m[1])) return -1;
        return cx.addElement(cx.elt('Tag', pos, pos + m[0].length));
      },
    },
  ],
};

export interface WikiTarget {
  path: string;
  sub: string;
  alias?: string;
}

/** Splits the inside of [[...]] into path, #subpath and |alias (a `\|` also separates the alias). */
export function parseWikiTarget(inner: string): WikiTarget {
  const bar = inner.search(/\\?\|/);
  const target = bar < 0 ? inner : inner.slice(0, bar);
  const alias = bar < 0 ? undefined : inner.slice(bar).replace(/^\\?\|/, '');
  const hash = target.indexOf('#');
  return {
    path: (hash < 0 ? target : target.slice(0, hash)).trim(),
    sub: hash < 0 ? '' : target.slice(hash + 1).trim(),
    alias: alias?.trim() || undefined,
  };
}
