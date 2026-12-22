// markdown-it plugins for Obsidian syntax: [[wikilinks]], ![[embeds]], #tags, $math$, callouts,
// task checkboxes, plus source-line attributes used for scroll sync. Rendering of the tokens
// they produce lives in render.ts, which owns the vault lookups.
import type MarkdownIt from 'markdown-it';
import { normalizeHeading } from './source';

type MD = MarkdownIt.MarkdownIt;
type StateInline = MarkdownIt.StateInline;
type StateBlock = MarkdownIt.StateBlock;
type StateCore = MarkdownIt.StateCore;

export interface WikiTarget {
  path: string;
  sub: string;
  alias?: string;
  embed: boolean;
}

/** Splits `path#sub|alias` (a `\|` in tables counts as the alias separator too). */
export function parseWikiTarget(inner: string, embed: boolean): WikiTarget {
  const m = /^(.*?)(?:\\?\|([\s\S]*))?$/.exec(inner)!;
  const target = m[1];
  const hash = target.indexOf('#');
  return {
    path: (hash < 0 ? target : target.slice(0, hash)).trim(),
    sub: hash < 0 ? '' : target.slice(hash + 1).trim(),
    alias: m[2]?.trim() || undefined,
    embed,
  };
}

/** Line info the core rules need; render.ts supplies the rest of the env. */
export interface LineEnv {
  file: string;
  lineOffset: number;
  depth: number;
}

export function wikilinks(md: MD): void {
  md.inline.ruler.before('image', 'wikilink', (state: StateInline, silent: boolean) => {
    const src = state.src;
    let pos = state.pos;
    const embed = src.charCodeAt(pos) === 0x21; /* ! */
    if (embed) pos++;
    if (src.charCodeAt(pos) !== 0x5b || src.charCodeAt(pos + 1) !== 0x5b) return false;
    const end = src.indexOf(']]', pos + 2);
    if (end < 0) return false;
    const inner = src.slice(pos + 2, end);
    if (!inner.trim() || inner.includes('\n') || inner.includes('[[')) return false;
    if (!silent) {
      const t = state.push('wikilink', '', 0);
      t.meta = parseWikiTarget(inner, embed) as unknown as Record<string, unknown>;
      t.markup = src.slice(state.pos, end + 2);
    }
    state.pos = end + 2;
    return true;
  });
}

const TAG = /#([^\s#!"$%&'()*+,.:;<=>?@[\]^`{|}~\\]+)/y;

export function tags(md: MD): void {
  md.inline.ruler.push('tag', (state: StateInline, silent: boolean) => {
    const src = state.src;
    const pos = state.pos;
    if (src.charCodeAt(pos) !== 0x23) return false;
    if (pos > 0 && !/\s/.test(src[pos - 1])) return false;
    TAG.lastIndex = pos;
    const m = TAG.exec(src);
    if (!m || /^\d+$/.test(m[1])) return false;
    if (!silent) {
      const t = state.push('tag', '', 0);
      t.content = m[1];
    }
    state.pos = pos + m[0].length;
    return true;
  });
}

export function math(md: MD): void {
  // \( inline \) and \[ display \]: before 'escape', which would otherwise eat the backslash.
  md.inline.ruler.before('escape', 'math_latex', (state: StateInline, silent: boolean) => {
    const src = state.src;
    const pos = state.pos;
    if (src.charCodeAt(pos) !== 0x5c) return false;
    const open = src[pos + 1];
    if (open !== '(' && open !== '[') return false;
    const end = src.indexOf(open === '(' ? '\\)' : '\\]', pos + 2);
    if (end < 0 || end === pos + 2) return false;
    if (!silent) {
      const t = state.push('math_inline', 'math', 0);
      t.content = src.slice(pos + 2, end);
      t.markup = open === '(' ? '$' : '$$';
    }
    state.pos = end + 2;
    return true;
  });

  md.inline.ruler.after('escape', 'math_inline', (state: StateInline, silent: boolean) => {
    const src = state.src;
    const pos = state.pos;
    if (src.charCodeAt(pos) !== 0x24) return false;
    if (src.charCodeAt(pos + 1) === 0x24) {
      const end = src.indexOf('$$', pos + 2);
      if (end < 0 || end === pos + 2) return false;
      if (!silent) {
        const t = state.push('math_inline', 'math', 0);
        t.content = src.slice(pos + 2, end);
        t.markup = '$$';
      }
      state.pos = end + 2;
      return true;
    }
    const first = src[pos + 1];
    if (!first || /\s/.test(first)) return false;
    let end = pos + 1;
    for (;;) {
      end = src.indexOf('$', end);
      if (end < 0) return false;
      if (src[end - 1] === '\\' || /\s/.test(src[end - 1]) || /\d/.test(src[end + 1] ?? '')) {
        end++;
        continue;
      }
      break;
    }
    if (!silent) {
      const t = state.push('math_inline', 'math', 0);
      t.content = src.slice(pos + 1, end);
      t.markup = '$';
    }
    state.pos = end + 1;
    return true;
  });

  md.block.ruler.before(
    'fence',
    'math_block',
    (state: StateBlock, startLine: number, endLine: number, silent: boolean) => {
      const start = state.bMarks[startLine] + state.tShift[startLine];
      if (state.sCount[startLine] - state.blkIndent >= 4) return false;
      const opener = state.src.slice(start, start + 2);
      if (opener !== '$$' && opener !== '\\[') return false;
      const closer = opener === '$$' ? '$$' : '\\]';
      const firstRest = state.src.slice(start + 2, state.eMarks[startLine]);
      let content: string;
      let last = startLine;
      if (firstRest.trim().endsWith(closer)) {
        content = firstRest.trim().slice(0, -2);
      } else {
        const body = [firstRest];
        let found = false;
        for (let line = startLine + 1; line < endLine; line++) {
          const text = state.src.slice(state.bMarks[line] + state.tShift[line], state.eMarks[line]);
          if (text.trimEnd().endsWith(closer)) {
            body.push(text.trimEnd().slice(0, -2));
            last = line;
            found = true;
            break;
          }
          body.push(text);
        }
        if (!found) return false;
        content = body.join('\n');
      }
      if (silent) return true;
      state.line = last + 1;
      const t = state.push('math_block', 'math', 0);
      t.block = true;
      t.content = content;
      t.map = [startLine, state.line];
      t.markup = '$$';
      return true;
    },
    { alt: ['paragraph', 'reference', 'blockquote', 'list'] },
  );
}

export interface CalloutMeta {
  type: string;
  fold: '' | '+' | '-';
  title: string;
}

export function callouts(md: MD): void {
  md.core.ruler.after('block', 'callout', (state: StateCore) => {
    const tokens = state.tokens;
    for (let i = 0; i < tokens.length; i++) {
      const open = tokens[i];
      if (open.type !== 'blockquote_open') continue;
      const p = tokens[i + 1];
      const inl = tokens[i + 2];
      if (p?.type !== 'paragraph_open' || inl?.type !== 'inline') continue;
      const lines = inl.content.split('\n');
      const m = /^\[!([^\]\s]+)\]([+-]?)[ \t]*(.*)$/.exec(lines[0]);
      if (!m) continue;
      const meta: CalloutMeta = { type: m[1].toLowerCase(), fold: m[2] as CalloutMeta['fold'], title: m[3].trim() };
      open.meta = { callout: meta };
      let depth = 0;
      for (let j = i; j < tokens.length; j++) {
        if (tokens[j].type === 'blockquote_open') depth++;
        else if (tokens[j].type === 'blockquote_close' && --depth === 0) {
          tokens[j].meta = { calloutClose: meta };
          break;
        }
      }
      const rest = lines.slice(1).join('\n');
      if (rest.trim()) inl.content = rest;
      else tokens.splice(i + 1, 3);
    }
  });
}

const esc = (s: string) =>
  s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

export function tasks(md: MD): void {
  md.core.ruler.push('tasks', (state: StateCore) => {
    const tk = state.tokens;
    const env = state.env as unknown as LineEnv;
    for (let i = 2; i < tk.length; i++) {
      const inl = tk[i];
      if (inl.type !== 'inline' || tk[i - 1].type !== 'paragraph_open' || tk[i - 2].type !== 'list_item_open') continue;
      const first = inl.children?.[0];
      if (!first || first.type !== 'text') continue;
      const m = /^\[(.)\](?:\s+|$)/.exec(first.content);
      if (!m) continue;
      first.content = first.content.slice(m[0].length);
      const li = tk[i - 2];
      const ch = m[1];
      li.attrJoin('class', ch === ' ' ? 'task-list-item' : 'task-list-item is-checked');
      li.attrSet('data-task', ch);
      const line = (li.map?.[0] ?? 0) + (env.lineOffset ?? 0);
      const cb = new state.Token('html_inline', '', 0);
      cb.content =
        `<input type="checkbox" class="task-list-item-checkbox" data-file="${esc(env.file ?? '')}" ` +
        `data-line="${line}"${ch === ' ' ? '' : ' checked'}>`;
      inl.children!.unshift(cb);
      for (let j = i - 3; j >= 0; j--) {
        const t = tk[j];
        if ((t.type === 'bullet_list_open' || t.type === 'ordered_list_open') && t.level === li.level - 1) {
          if (!String(t.attrGet("class") ?? "").includes('contains-task-list')) t.attrJoin('class', 'contains-task-list');
          break;
        }
      }
    }
  });
}

const LINE_TOKENS = new Set([
  'paragraph_open', 'heading_open', 'list_item_open', 'blockquote_open', 'table_open', 'tr_open',
  'fence', 'code_block', 'math_block', 'hr', 'html_block',
]);

/**
 * `data-line` on top-level blocks (for keeping the reader and the text editor at the same place
 * when switching) and `data-heading` on headings (for `[[note#heading]]` scroll targets).
 */
export function sourceLines(md: MD): void {
  md.core.ruler.push('source_lines', (state: StateCore) => {
    const env = state.env as unknown as LineEnv;
    const tk = state.tokens;
    for (let i = 0; i < tk.length; i++) {
      const t = tk[i];
      if (t.type === 'heading_open') t.attrSet('data-heading', normalizeHeading(tk[i + 1]?.content ?? ''));
      if (env.depth === 0 && t.map && LINE_TOKENS.has(t.type)) t.attrSet('data-line', String(t.map[0] + (env.lineOffset ?? 0)));
    }
  });
}
