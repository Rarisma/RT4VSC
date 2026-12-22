// Renders an Obsidian note to HTML for the reader webview. Pure (no vscode import): the host
// supplies file reads, link resolution and webview resource URLs through RenderHost.
import hljs from 'highlight.js/lib/common';
import katex from 'katex';
import MarkdownIt from 'markdown-it';

type MD = MarkdownIt.MarkdownIt;
import footnote from 'markdown-it-footnote';
import mark from 'markdown-it-mark';
import { AUDIO_EXT, IMAGE_EXT, VIDEO_EXT, extOf, noteName } from '../vault';
import { calloutStyle, icon } from './icons';
import { CalloutMeta, LineEnv, WikiTarget, callouts, math, sourceLines, tags, tasks, wikilinks } from './plugins';
import { extractSection, prepare } from './source';

export interface RenderHost {
  /** Resolves a link path (no #subpath) from the given note; undefined when nothing matches. */
  resolve(link: string, from: string): string | undefined;
  /** Current text of a note (open editor contents win over disk); undefined if unreadable. */
  read(file: string): string | undefined;
  /** URL the webview can load a vault file from. */
  resourceUrl(file: string): string;
}

interface Env extends LineEnv {
  [key: string | symbol]: unknown;
  host: RenderHost;
  /** Notes we're inside of, to stop `![[a]]` → `![[b]]` → `![[a]]` loops. */
  stack: string[];
  /** Every note this render read, so the reader can re-render when one changes. */
  deps: Set<string>;
}

const MAX_EMBED_DEPTH = 4;

/** A copy of env for a nested render, without the outer note's footnotes (markdown-it-footnote
 * keeps them on env and would print the list again at the end of every nested render). */
function isolated(env: Env): Env {
  const copy = { ...env };
  delete copy.footnotes;
  return copy;
}

export const esc = (s: string): string =>
  s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

const SCHEME = /^[a-z][a-z0-9+.-]*:/i;

function createMarkdown(): MD {
  const md: MD = new MarkdownIt({
    html: true,
    linkify: true,
    breaks: true, // Obsidian's default: a single newline is a line break.
    highlight: (code, lang) => {
      const l = (lang ?? '').toLowerCase();
      if (l && hljs.getLanguage(l)) {
        try {
          return hljs.highlight(code, { language: l, ignoreIllegals: true }).value;
        } catch {
          /* fall through to plain */
        }
      }
      return '';
    },
  });
  md.use(footnote).use(mark).use(wikilinks).use(tags).use(math).use(callouts).use(tasks).use(sourceLines);
  // Obsidian doesn't make indented lines into code blocks: people indent paragraphs with tabs.
  md.disable('code');

  // A paragraph holding only block embeds (notes, PDFs) mustn't wrap them in <p>.
  md.core.ruler.push('embed_paragraphs', (state) => {
    const tk = state.tokens;
    for (let i = 1; i < tk.length - 1; i++) {
      const inl = tk[i];
      if (inl.type !== 'inline' || tk[i - 1].type !== 'paragraph_open') continue;
      const kids = inl.children ?? [];
      const blocky = kids.filter((k) => k.type === 'wikilink' && (k.meta as unknown as WikiTarget).embed && !isMedia((k.meta as unknown as WikiTarget).path));
      if (blocky.length === 0) continue;
      const onlyEmbeds = kids.every(
        (k) => blocky.includes(k) || k.type === 'softbreak' || (k.type === 'text' && !k.content.trim()),
      );
      if (onlyEmbeds) {
        tk[i - 1].hidden = true;
        tk[i + 1].hidden = true;
      }
    }
  });

  const r = md.renderer.rules;

  r.wikilink = (tokens, idx, _opts, env) => renderWikilink(md, tokens[idx].meta as unknown as WikiTarget, env as unknown as Env);

  r.tag = (tokens, idx) => {
    const tag = tokens[idx].content;
    return `<a href="#" class="tag" data-tag="#${esc(tag)}">#${esc(tag)}</a>`;
  };

  const tex = (src: string, displayMode: boolean) =>
    katex.renderToString(src, { displayMode, throwOnError: false, output: 'htmlAndMathml', trust: false, strict: 'ignore' });
  r.math_inline = (tokens, idx) => {
    const t = tokens[idx];
    return `<span class="math math-inline">${tex(t.content, t.markup === '$$')}</span>`;
  };
  r.math_block = (tokens, idx, opts, _env, self) =>
    `<div class="math math-block"${self.renderAttrs(tokens[idx])}>${tex(tokens[idx].content, true)}</div>\n`;

  r.blockquote_open = (tokens, idx, opts, rawEnv, self) => {
    const env = rawEnv as unknown as Env;
    const c = (tokens[idx].meta as { callout?: CalloutMeta } | null)?.callout;
    if (!c) return self.renderToken(tokens, idx, opts);
    const style = calloutStyle(c.type);
    const title = c.title ? md.renderInline(c.title, isolated(env)) : esc(c.type[0].toUpperCase() + c.type.slice(1));
    const head = `<div class="callout-icon">${style.icon}</div><div class="callout-title-inner">${title}</div>`;
    const attrs = `data-callout="${esc(c.type)}" data-callout-kind="${style.kind}"${self.renderAttrs(tokens[idx])}`;
    if (c.fold) {
      return (
        `<details class="callout is-collapsible" ${attrs}${c.fold === '+' ? ' open' : ''}>` +
        `<summary class="callout-title">${head}<div class="callout-fold">${icon('chevronDown')}</div></summary>` +
        `<div class="callout-content">\n`
      );
    }
    return `<div class="callout" ${attrs}><div class="callout-title">${head}</div><div class="callout-content">\n`;
  };
  r.blockquote_close = (tokens, idx, opts, _env, self) => {
    const c = (tokens[idx].meta as { calloutClose?: CalloutMeta } | null)?.calloutClose;
    if (!c) return self.renderToken(tokens, idx, opts);
    return c.fold ? '</div></details>\n' : '</div></div>\n';
  };

  const defaultFence = r.fence!;
  r.fence = (tokens, idx, opts, env, self) => {
    const t = tokens[idx];
    const lang = t.info.trim().split(/\s+/)[0].toLowerCase();
    if (lang === 'mermaid') return `<pre class="mermaid"${self.renderAttrs(t)}>${esc(t.content)}</pre>\n`;
    const html = defaultFence(tokens, idx, opts, env, self);
    return lang ? html.replace('<pre>', `<pre class="language-${esc(lang)}">`) : html;
  };

  r.link_open = (tokens, idx, opts, rawEnv, self) => {
    const env = rawEnv as unknown as Env;
    const t = tokens[idx];
    const href = String(t.attrGet("href") ?? "");
    if (SCHEME.test(href) && !/^file:/i.test(href)) {
      t.attrJoin('class', 'external-link');
      t.attrSet('target', '_blank');
      t.attrSet('rel', 'noopener');
    } else if (href && !href.startsWith('#')) {
      const [p, ...rest] = safeDecode(href).split('#');
      const sub = rest.join('#');
      const file = p ? env.host.resolve(p, env.file) : env.file;
      t.attrJoin('class', file ? 'internal-link' : 'internal-link is-unresolved');
      t.attrSet('href', '#');
      t.attrSet('data-href', p + (sub ? `#${sub}` : ''));
      if (file) t.attrSet('data-file', file);
      if (sub) t.attrSet('data-sub', sub);
    }
    return self.renderToken(tokens, idx, opts);
  };

  r.image = (tokens, idx, opts, rawEnv, self) => {
    const env = rawEnv as unknown as Env;
    const t = tokens[idx];
    const src = String(t.attrGet("src") ?? "");
    if (src && !SCHEME.test(src)) {
      const file = env.host.resolve(safeDecode(src), env.file);
      if (file) t.attrSet('src', env.host.resourceUrl(file));
    }
    let alt = self.renderInlineAsText(t.children ?? [], opts, env);
    const size = /^(.*?)\|(\d+)(?:x(\d+))?$/.exec(alt);
    if (size) {
      alt = size[1];
      t.attrSet('width', size[2]);
      if (size[3]) t.attrSet('height', size[3]);
    }
    t.attrSet('alt', alt);
    return `<img${self.renderAttrs(t)}>`;
  };

  return md;
}

function safeDecode(s: string): string {
  try {
    return decodeURIComponent(s);
  } catch {
    return s;
  }
}

function isMedia(linkPath: string): boolean {
  const e = extOf(linkPath);
  return IMAGE_EXT.has(e) || AUDIO_EXT.has(e) || VIDEO_EXT.has(e);
}

function linkAttrs(target: WikiTarget, file: string | undefined): string {
  const href = target.path + (target.sub ? `#${target.sub}` : '');
  return (
    ` href="#" data-href="${esc(href)}"` +
    (file ? ` data-file="${esc(file)}"` : '') +
    (target.sub ? ` data-sub="${esc(target.sub)}"` : '')
  );
}

function renderWikilink(md: MD, target: WikiTarget, env: Env): string {
  const file = target.path ? env.host.resolve(target.path, env.file) : env.file;
  if (target.embed) return renderEmbed(md, target, file, env);
  const sub = target.sub.replace(/^\^/, '').split('#').filter(Boolean).join(' > ');
  const label = target.alias ?? (target.path ? (sub ? `${target.path} > ${sub}` : target.path) : sub);
  const cls = file ? 'internal-link' : 'internal-link is-unresolved';
  return `<a class="${cls}"${linkAttrs(target, file)}>${esc(label)}</a>`;
}

function renderEmbed(md: MD, target: WikiTarget, file: string | undefined, env: Env): string {
  if (!file) {
    return `<span class="internal-embed is-unresolved"><a class="internal-link is-unresolved"${linkAttrs(target, undefined)}>${esc(target.path)}</a></span>`;
  }
  const ext = extOf(file);
  const name = file.split(/[\\/]/).pop()!;
  const url = esc(env.host.resourceUrl(file));
  if (IMAGE_EXT.has(ext)) {
    const size = /^(\d+)(?:x(\d+))?$/.exec(target.alias ?? '');
    const dims = size ? ` width="${size[1]}"${size[2] ? ` height="${size[2]}"` : ''}` : '';
    const alt = esc(size ? name : target.alias ?? name);
    return `<span class="internal-embed image-embed"><img src="${url}" alt="${alt}"${dims}></span>`;
  }
  if (AUDIO_EXT.has(ext) && !VIDEO_EXT.has(ext)) return `<span class="internal-embed media-embed"><audio controls src="${url}"></audio></span>`;
  if (VIDEO_EXT.has(ext)) return `<span class="internal-embed media-embed"><video controls src="${url}"></video></span>`;
  if (ext !== 'md') {
    return (
      `<div class="internal-embed file-embed"><a class="internal-link file-embed-link"${linkAttrs(target, file)}>` +
      `${icon('fileText')}<span class="file-embed-title">${esc(name)}</span></a></div>`
    );
  }

  const openLink = `<a class="markdown-embed-link" title="Open link" aria-label="Open link"${linkAttrs(target, file)}>${icon('link')}</a>`;
  if (env.depth >= MAX_EMBED_DEPTH || env.stack.includes(file) || file === env.file) {
    return `<div class="internal-embed markdown-embed is-loop">${openLink}<div class="markdown-embed-content"><p class="embed-note">Can’t embed ${esc(noteName(file))} inside itself.</p></div></div>`;
  }
  const text = env.host.read(file);
  env.deps.add(file);
  if (text === undefined) {
    return `<div class="internal-embed markdown-embed">${openLink}<div class="markdown-embed-content"><p class="embed-note">Couldn’t read ${esc(name)}.</p></div></div>`;
  }
  const section = target.sub ? extractSection(text, target.sub) : { text, startLine: 0 };
  const title = target.sub ? '' : `<div class="markdown-embed-title">${esc(noteName(file))}</div>`;
  const inner = section
    ? renderBody(md, section.text, { ...isolated(env), file, depth: env.depth + 1, stack: [...env.stack, env.file], lineOffset: section.startLine }).html
    : `<p class="embed-note">Unable to find section #${esc(target.sub)} in ${esc(noteName(file))}</p>`;
  return `<div class="internal-embed markdown-embed" data-file="${esc(file)}">${openLink}${title}<div class="markdown-embed-content">${inner}</div></div>`;
}

const PROPERTY_ICON = (key: string, value: unknown): string => {
  if (/^tags?$/i.test(key)) return icon('tags');
  if (/^(aliases|cssclasses)$/i.test(key) || Array.isArray(value)) return icon('list');
  if (value instanceof Date || /^\d{4}-\d{2}-\d{2}/.test(String(value))) return icon('calendar');
  if (typeof value === 'boolean') return icon('squareCheck');
  if (typeof value === 'number') return icon('hash');
  return icon('text');
};

function renderProperties(md: MD, props: Record<string, unknown>, env: Env): string {
  const scalar = (v: unknown): string => {
    if (v === null || v === undefined) return '';
    if (v instanceof Date) return esc(v.toISOString().replace(/T00:00:00\.000Z$/, '').replace('T', ' ').replace(/:00\.000Z$/, ''));
    if (typeof v === 'boolean') return `<input type="checkbox" disabled${v ? ' checked' : ''}>`;
    if (typeof v === 'object') return esc(JSON.stringify(v));
    return md.renderInline(String(v), isolated(env));
  };
  const rows = Object.entries(props).map(([key, value]) => {
    let html: string;
    if (/^tags?$/i.test(key)) {
      const list = Array.isArray(value) ? value : String(value ?? '').split(/[,\s]+/).filter(Boolean);
      html = list
        .map((t) => String(t).replace(/^#/, ''))
        .map((t) => `<a href="#" class="tag" data-tag="#${esc(t)}">${esc(t)}</a>`)
        .join('');
    } else if (Array.isArray(value)) {
      html = value.map((v) => `<span class="multi-select-pill">${scalar(v)}</span>`).join('');
    } else {
      html = scalar(value);
    }
    return (
      `<div class="metadata-property" data-property-key="${esc(key)}">` +
      `<div class="metadata-property-key"><span class="metadata-property-icon">${PROPERTY_ICON(key, value)}</span>` +
      `<span class="metadata-property-name">${esc(key)}</span></div>` +
      `<div class="metadata-property-value">${html || '<span class="metadata-empty">Empty</span>'}</div></div>`
    );
  });
  return `<div class="metadata-container"><div class="metadata-properties-heading">Properties</div><div class="metadata-content">${rows.join('')}</div></div>`;
}

function renderBody(md: MD, src: string, env: Env): { html: string; properties?: string } {
  const prepared = prepare(src);
  const html = md.render(prepared.body, env);
  let properties: string | undefined;
  if (prepared.properties && Object.keys(prepared.properties).length) properties = renderProperties(md, prepared.properties, env);
  else if (prepared.propertiesError) properties = `<div class="metadata-container metadata-error">Invalid properties: ${esc(prepared.propertiesError)}</div>`;
  return { html, properties };
}

export interface Rendered {
  html: string;
  deps: Set<string>;
}

export class NoteRenderer {
  private readonly md: MD = createMarkdown();

  constructor(private readonly host: RenderHost) {}

  /** A whole note as the reader shows it: inline title, properties, then the body. */
  render(src: string, file: string): Rendered {
    const env: Env = { host: this.host, file, depth: 0, stack: [], deps: new Set(), lineOffset: 0 };
    const body = renderBody(this.md, src, env);
    const html = `<div class="inline-title">${esc(noteName(file))}</div>` + (body.properties ?? '') + body.html;
    return { html, deps: env.deps };
  }

  /** One piece of a note for the editing view: a block (callout, table, math, properties, …) or an
   * inline element (embed, image, math). Checkbox data-line values count from the piece's first line. */
  part(src: string, file: string, inline: boolean): Rendered {
    const env: Env = { host: this.host, file, depth: 0, stack: [], deps: new Set(), lineOffset: 0 };
    if (inline) return { html: this.md.renderInline(src, env), deps: env.deps };
    const body = renderBody(this.md, src, env);
    return { html: (body.properties ?? '') + body.html, deps: env.deps };
  }

  /** What the hover popover shows for a link: the note (or its #section), without properties. */
  preview(file: string, sub?: string): string {
    const text = this.host.read(file);
    if (text === undefined) return `<p class="embed-note">Couldn’t read ${esc(noteName(file))}.</p>`;
    const section = sub ? extractSection(text, sub) : { text, startLine: 0 };
    if (!section) return `<p class="embed-note">Unable to find section #${esc(sub!)} in ${esc(noteName(file))}</p>`;
    const env: Env = { host: this.host, file, depth: 1, stack: [], deps: new Set(), lineOffset: section.startLine };
    const title = sub ? '' : `<div class="inline-title">${esc(noteName(file))}</div>`;
    return title + renderBody(this.md, section.text, env).html;
  }
}
