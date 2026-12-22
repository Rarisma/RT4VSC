// Pi chat webview: transcript (streaming markdown, thinking, tool cards with diffs and live output),
// composer (/commands, @files, pasted images, steering while Pi works), model/thinking pickers,
// context meter, and dialogs/statuses/widgets from Pi extensions.
import MarkdownIt from 'markdown-it';
import hljs from 'highlight.js/lib/common';
import { countPatch, filterFuzzy, parsePatch, summarizeTool, toolOutputText } from './model';

declare function acquireVsCodeApi(): { postMessage(m: unknown): void; getState(): any; setState(s: any): void };
const vscode = acquireVsCodeApi();
const post = (m: unknown) => vscode.postMessage(m);

// ---- tiny DOM helper -----------------------------------------------------------------------------
type Child = Node | string | null | undefined | false;
function h<K extends keyof HTMLElementTagNameMap>(tag: K, props: Record<string, any> = {}, ...kids: Child[]): HTMLElementTagNameMap[K] {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props)) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'class') el.className = v;
    else if (k === 'text') el.textContent = v;
    else if (k.startsWith('on')) el.addEventListener(k.slice(2).toLowerCase(), v);
    else if (k === 'dataset') Object.assign(el.dataset, v);
    else el.setAttribute(k, v === true ? '' : String(v));
  }
  for (const c of kids) if (c !== null && c !== undefined && c !== false) el.append(c);
  return el;
}
const icon = (name: string, extra = '') => h('span', { class: `codicon codicon-${name} ${extra}`.trim(), 'aria-hidden': 'true' });

// ---- markdown --------------------------------------------------------------------------------------
const md = new MarkdownIt({
  html: false,
  linkify: true,
  breaks: false,
  highlight: (code: string, lang: string) => {
    const l = (lang || '').toLowerCase();
    try {
      if (l && hljs.getLanguage(l)) return hljs.highlight(code, { language: l, ignoreIllegals: true }).value;
    } catch {
      /* plain */
    }
    return '';
  },
});
md.renderer.rules.link_open = (tokens, idx) => {
  const href = String(tokens[idx].attrGet('href') ?? '');
  return `<a class="md-link" href="#" data-href="${md.utils.escapeHtml(href)}" title="${md.utils.escapeHtml(href)}">`;
};
const PATHISH = /^(?:\.{0,2}\/)?[\w@.+-]+(?:\/[\w@.+-]+)*\.[A-Za-z0-9]{1,8}(?::\d+(?:-\d+)?)?$/;
md.renderer.rules.code_inline = (tokens, idx) => {
  const c = tokens[idx].content;
  const esc = md.utils.escapeHtml(c);
  return PATHISH.test(c) ? `<code class="maybe-path" data-path="${esc}" title="Open ${esc}">${esc}</code>` : `<code>${esc}</code>`;
};
const fenceRule = md.renderer.rules.fence!;
md.renderer.rules.fence = (tokens, idx, opts, env, self) => {
  const lang = tokens[idx].info.trim().split(/\s+/)[0];
  const inner = fenceRule(tokens, idx, opts, env, self);
  return `<div class="code-block">${lang ? `<span class="code-lang">${md.utils.escapeHtml(lang)}</span>` : ''}<button class="code-copy" title="Copy"><span class="codicon codicon-copy"></span></button>${inner}</div>`;
};

// ---- state -------------------------------------------------------------------------------------------
interface Model {
  id: string;
  name?: string;
  provider: string;
  reasoning?: boolean;
  input?: string[];
  contextWindow?: number;
}
const S = {
  busy: false,
  models: [] as Model[],
  model: undefined as Model | undefined,
  levels: ['off'] as string[],
  thinking: 'off',
  commands: [] as { name: string; description?: string; source?: string }[],
  files: undefined as string[] | undefined,
  cwd: '',
  images: [] as { data: string; mimeType: string; url: string }[],
  history: (vscode.getState()?.history as string[]) ?? [],
  historyPos: -1,
  userCount: 0,
};
const saveState = () => vscode.setState({ history: S.history.slice(-100), draft: input.value });

// ---- layout ------------------------------------------------------------------------------------------
const app = document.getElementById('app')!;
const transcript = h('div', { class: 'transcript', role: 'log', 'aria-live': 'polite' });
const empty = h(
  'div',
  { class: 'empty' },
  h('div', { class: 'empty-logo', text: 'π' }),
  h('div', { class: 'empty-title', text: 'Ask Pi anything' }),
  h(
    'ul',
    { class: 'empty-tips' },
    h('li', {}, h('kbd', { text: '@' }), ' mention a file'),
    h('li', {}, h('kbd', { text: '/' }), ' commands, skills and prompt templates'),
    h('li', {}, 'Paste an image, or select code and run ', h('em', { text: 'Pi: Add Selection to Chat' })),
    h('li', {}, 'Type while Pi works to steer it'),
  ),
);
const jump = h('button', { class: 'jump hidden', title: 'Scroll to the latest message', onclick: () => scrollToBottom(true) }, icon('arrow-down'));
const banner = h('div', { class: 'banner hidden' });
const dialogs = h('div', { class: 'dialogs' });
const widgetsAbove = h('div', { class: 'widgets' });
const queueEl = h('div', { class: 'queue hidden' });
const attachments = h('div', { class: 'attachments hidden' });
const input = h('textarea', { class: 'input', rows: '1', placeholder: 'Ask Pi…  (@ files, / commands)', 'aria-label': 'Message Pi' }) as HTMLTextAreaElement;
const popup = h('div', { class: 'popup hidden', role: 'listbox' });
const sendBtn = h('button', { class: 'send', title: 'Send (Enter)' }, icon('send'));
const modelSel = h('select', { class: 'picker model', title: 'Model' }) as HTMLSelectElement;
const thinkSel = h('select', { class: 'picker thinking', title: 'Thinking level' }) as HTMLSelectElement;
const meter = h('div', { class: 'meter', title: '' }, h('div', { class: 'meter-bar' }, h('div', { class: 'meter-fill' })), h('span', { class: 'meter-text' }));
const hint = h('div', { class: 'hint hidden' });
const statusLine = h('div', { class: 'ext-status' });
const toast = h('div', { class: 'toast hidden' });
const composer = h(
  'div',
  { class: 'composer' },
  attachments,
  h('div', { class: 'input-wrap' }, input, popup),
  h('div', { class: 'toolbar' }, modelSel, thinkSel, meter, h('span', { class: 'spacer' }), sendBtn),
  hint,
);
app.append(transcript, jump, banner, h('div', { class: 'bottom' }, dialogs, widgetsAbove, queueEl, composer, statusLine, toast));
transcript.append(empty);
input.value = vscode.getState()?.draft ?? '';

// ---- scrolling ---------------------------------------------------------------------------------------
let stick = true;
const nearBottom = () => transcript.scrollHeight - transcript.scrollTop - transcript.clientHeight < 60;
transcript.addEventListener('scroll', () => {
  stick = nearBottom();
  jump.classList.toggle('hidden', stick);
});
function scrollToBottom(force = false) {
  if (force) stick = true;
  if (stick) transcript.scrollTop = transcript.scrollHeight;
  jump.classList.toggle('hidden', stick);
}
function addToTranscript(el: HTMLElement) {
  empty.remove();
  transcript.append(el);
  scrollToBottom();
}

// ---- transcript: messages ----------------------------------------------------------------------------
interface Block {
  kind: 'text' | 'thinking';
  el: HTMLElement;
  raw: string;
  pending: boolean;
}
interface AssistantView {
  el: HTMLElement;
  blocks: Map<number, Block>;
}
let live: AssistantView | undefined;
const cards = new Map<string, ToolCard>();

function textOf(content: unknown): string {
  if (typeof content === 'string') return content;
  if (Array.isArray(content)) return content.filter((c) => c?.type === 'text').map((c) => c.text).join('\n');
  return '';
}

function userBubble(msg: any): HTMLElement {
  const index = S.userCount++;
  const text = textOf(msg.content);
  const imgs = Array.isArray(msg.content) ? msg.content.filter((c: any) => c?.type === 'image') : [];
  const body = h('div', { class: 'user-text' });
  body.textContent = text;
  const actions = h(
    'div',
    { class: 'msg-actions' },
    h('button', { title: 'Copy', onclick: () => copy(text) }, icon('copy')),
    h('button', { title: 'Edit and resend from here (forks the session)', onclick: () => post({ type: 'forkFrom', userIndex: index }) }, icon('edit')),
  );
  return h(
    'div',
    { class: 'msg user' },
    imgs.length ? h('div', { class: 'user-images' }, ...imgs.map((i: any) => h('img', { src: `data:${i.mimeType};base64,${i.data}` }))) : null,
    body,
    actions,
  );
}

function newAssistant(): AssistantView {
  const el = h('div', { class: 'msg assistant' });
  addToTranscript(el);
  return { el, blocks: new Map() };
}

let renderQueued = new Set<Block>();
let rafPending = false;
function scheduleRender(b: Block) {
  renderQueued.add(b);
  if (rafPending) return;
  rafPending = true;
  requestAnimationFrame(() => {
    rafPending = false;
    const q = renderQueued;
    renderQueued = new Set();
    for (const blk of q) renderBlock(blk);
    scrollToBottom();
  });
}
function renderBlock(b: Block) {
  if (b.kind === 'text') {
    b.el.innerHTML = md.render(b.raw);
    b.el.classList.toggle('streaming', b.pending);
  } else {
    const body = b.el.querySelector('.thinking-body') as HTMLElement;
    body.textContent = b.raw;
    const sum = b.el.querySelector('.thinking-summary') as HTMLElement;
    const firstLine = b.raw.trim().split('\n')[0] ?? '';
    sum.textContent = b.pending ? 'Thinking…' : firstLine ? `Thought: ${firstLine.slice(0, 80)}${firstLine.length > 80 ? '…' : ''}` : 'Thought';
    b.el.classList.toggle('streaming', b.pending);
  }
}
function textBlock(view: AssistantView, index: number, raw = '', pending = true): Block {
  const el = h('div', { class: 'md' });
  const b: Block = { kind: 'text', el, raw, pending };
  view.blocks.set(index, b);
  view.el.append(el);
  return b;
}
function thinkingBlock(view: AssistantView, index: number, raw = '', pending = true): Block {
  const el = h('details', { class: 'thinking' }, h('summary', {}, icon('lightbulb'), h('span', { class: 'thinking-summary' })), h('div', { class: 'thinking-body' }));
  const b: Block = { kind: 'thinking', el, raw, pending };
  view.blocks.set(index, b);
  view.el.append(el);
  return b;
}

/** Renders a complete assistant message (history, or the authoritative message_end). */
function fillAssistant(view: AssistantView, msg: any) {
  const content: any[] = Array.isArray(msg.content) ? msg.content : [];
  content.forEach((c, i) => {
    let b = view.blocks.get(i);
    if (c?.type === 'text') {
      if (!b) b = textBlock(view, i);
      b.raw = c.text ?? '';
      b.pending = false;
      renderBlock(b);
    } else if (c?.type === 'thinking') {
      if (!c.thinking && c.redacted) return;
      if (!b) b = thinkingBlock(view, i);
      b.raw = c.thinking ?? '';
      b.pending = false;
      renderBlock(b);
    } else if (c?.type === 'toolCall') {
      const card = cards.get(c.id) ?? new ToolCard(c.id, c.name);
      if (!card.el.isConnected) view.el.append(card.el);
      card.setArgs(c.arguments ?? {});
    }
  });
  if ((msg.stopReason === 'error' || msg.stopReason === 'aborted') && !view.el.querySelector('.msg-error')) {
    view.el.append(
      h('div', { class: `msg-error ${msg.stopReason}` }, icon(msg.stopReason === 'aborted' ? 'debug-stop' : 'error'), h('span', { text: msg.stopReason === 'aborted' ? 'Stopped.' : msg.errorMessage || 'The model returned an error.' })),
    );
  }
  if (!view.el.childElementCount) view.el.remove();
}

function notice(text: string, cls = '', detail?: string): HTMLElement {
  const el = detail
    ? h('details', { class: `notice ${cls}` }, h('summary', { text }), h('div', { class: 'notice-detail md' }))
    : h('div', { class: `notice ${cls}`, text });
  if (detail) (el.querySelector('.notice-detail') as HTMLElement).innerHTML = md.render(detail);
  addToTranscript(el);
  return el;
}

function renderMessage(msg: any) {
  switch (msg?.role) {
    case 'user':
      live = undefined;
      addToTranscript(userBubble(msg));
      return;
    case 'assistant':
      fillAssistant(newAssistant(), msg);
      return;
    case 'toolResult': {
      const card = cards.get(msg.toolCallId) ?? new ToolCard(msg.toolCallId, msg.toolName);
      if (!card.el.isConnected) addToTranscript(card.el);
      card.setResult(msg, !!msg.isError);
      return;
    }
    case 'bashExecution': {
      const card = new ToolCard(`bash-${msg.timestamp}`, 'bash', true);
      card.setArgs({ command: msg.command });
      card.setResult({ content: [{ type: 'text', text: msg.output }], details: { exit_code: msg.exitCode } }, (msg.exitCode ?? 0) !== 0);
      addToTranscript(card.el);
      return;
    }
    case 'compactionSummary':
      notice(`Conversation compacted (${fmtTokens(msg.tokensBefore)} tokens before)`, 'compaction', msg.summary);
      return;
    case 'branchSummary':
      notice('Summary of the branch you left', 'branch', msg.summary);
      return;
    case 'custom':
      if (msg.display) {
        const el = h('div', { class: 'msg custom md' });
        el.innerHTML = md.render(textOf(msg.content));
        addToTranscript(el);
      }
      return;
  }
}

// ---- tool cards ----------------------------------------------------------------------------------------
class ToolCard {
  el: HTMLElement;
  private head: HTMLElement;
  private body: HTMLElement;
  private args: Record<string, any> = {};
  private status: 'pending' | 'running' | 'done' | 'error' = 'pending';
  private userToggled = false;
  file?: string;

  constructor(
    readonly id: string,
    readonly name: string,
    readonly userRan = false,
  ) {
    this.head = h('div', { class: 'tool-head', role: 'button', tabindex: '0' });
    this.body = h('div', { class: 'tool-body' });
    this.el = h('div', { class: `tool tool-${name}`, dataset: { id } }, this.head, this.body);
    this.head.addEventListener('click', (e) => {
      if ((e.target as HTMLElement).closest('.tool-action, .tool-target-link')) return;
      this.userToggled = true;
      this.el.classList.toggle('open');
    });
    this.head.addEventListener('keydown', (e) => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        this.userToggled = true;
        this.el.classList.toggle('open');
      }
    });
    cards.set(id, this);
    this.renderHead();
  }

  setArgs(args: Record<string, any>) {
    this.args = args ?? {};
    this.renderHead();
    if (this.name === 'edit' && Array.isArray(this.args.edits) && !this.body.querySelector('.diff')) {
      // Show the intended change until the real patch arrives.
      this.body.replaceChildren(editPreview(this.args.edits));
      if (!this.userToggled) this.el.classList.add('open');
    }
  }

  setRunning(partial?: any) {
    this.status = 'running';
    this.el.dataset.status = 'running';
    this.renderHead();
    if (partial) {
      const text = toolOutputText(partial);
      if (text) {
        this.body.replaceChildren(outputBlock(text, true));
        if (!this.userToggled && (this.name === 'bash' || this.userRan)) this.el.classList.add('open');
      }
    }
  }

  setResult(result: any, isError: boolean) {
    this.status = isError ? 'error' : 'done';
    this.el.dataset.status = this.status;
    const kids: Node[] = [];
    const patch: string | undefined = result?.details?.patch;
    if (patch) kids.push(diffBlock(patch));
    const text = toolOutputText(result);
    const images = Array.isArray(result?.content) ? result.content.filter((c: any) => c?.type === 'image') : [];
    if (text && !(patch && !isError)) kids.push(outputBlock(text, false));
    for (const img of images) kids.push(h('img', { class: 'tool-image', src: `data:${img.mimeType};base64,${img.data}` }));
    if (!kids.length && this.name === 'write' && typeof this.args.content === 'string') kids.push(outputBlock(this.args.content, false, this.args.path));
    this.body.replaceChildren(...kids);
    // Pi's bash tool reports its exit code in structuredContent; edit puts its patch in details.
    this.extra = { ...(result?.structuredContent ?? {}), ...(result?.details ?? {}) };
    this.renderHead();
    if (!this.userToggled) this.el.classList.toggle('open', isError || ((this.name === 'edit' || this.name === 'write') && !!patch));
  }

  private extra: any;
  canDiff = false;
  reverted = false;

  renderHead() {
    const s = summarizeTool(this.name, this.args, this.extra, patchCounts(this.extra?.patch));
    const statusIcon =
      this.status === 'running' || this.status === 'pending'
        ? icon('loading', 'codicon-modifier-spin')
        : this.status === 'error'
          ? icon('error')
          : icon('check');
    const target = s.target
      ? s.path
        ? h('a', { class: 'tool-target tool-target-link', href: '#', title: `Open ${s.path}`, onclick: (e: Event) => (e.preventDefault(), post({ type: 'openFile', path: s.path, line: s.line })) }, s.target)
        : h('span', { class: 'tool-target', title: s.target }, s.target)
      : null;
    const actions: Child[] = [];
    if (this.canDiff && this.file && !this.reverted && this.status !== 'running') {
      actions.push(
        h('button', { class: 'tool-action', title: 'Open the diff in VS Code', onclick: () => post({ type: 'diff', callId: this.id, path: this.file }) }, icon('diff')),
        h('button', { class: 'tool-action', title: 'Revert this change', onclick: () => post({ type: 'revert', callId: this.id, path: this.file }) }, icon('discard')),
      );
    }
    this.head.replaceChildren(
      h('span', { class: 'tool-icon' }, icon(s.icon)),
      h('span', { class: 'tool-name', text: s.verb }),
      target ?? '',
      s.meta ? h('span', { class: `tool-meta ${s.metaClass ?? ''}`, text: s.meta }) : '',
      this.reverted ? h('span', { class: 'tool-meta reverted', text: 'reverted' }) : '',
      h('span', { class: 'spacer' }),
      ...(actions.filter(Boolean) as Node[]),
      h('span', { class: 'tool-status' }, statusIcon),
      h('span', { class: 'tool-chevron' }, icon('chevron-right')),
    );
  }
}

function patchCounts(patch: unknown) {
  return typeof patch === 'string' ? countPatch(patch) : undefined;
}

function outputBlock(text: string, live: boolean, filePath?: string): HTMLElement {
  const LIMIT = 6000;
  const pre = h('pre', { class: `tool-output${live ? ' live' : ''}` });
  const lang = filePath?.split('.').pop()?.toLowerCase();
  const show = (t: string) => {
    if (lang && hljs.getLanguage(lang)) pre.innerHTML = hljs.highlight(t, { language: lang, ignoreIllegals: true }).value;
    else pre.textContent = t;
  };
  if (text.length > LIMIT) {
    show(text.slice(0, LIMIT));
    const more = h('button', { class: 'show-more', text: `Show all (${Math.round(text.length / 1000)}k chars)`, onclick: () => (show(text), more.remove()) });
    const wrap = h('div', {}, pre, more);
    if (live) requestAnimationFrame(() => (pre.scrollTop = pre.scrollHeight));
    return wrap;
  }
  show(text);
  if (live) requestAnimationFrame(() => (pre.scrollTop = pre.scrollHeight));
  return pre;
}

function diffBlock(patch: string): HTMLElement {
  const wrap = h('div', { class: 'diff' });
  for (const line of parsePatch(patch)) {
    if (line.kind === 'header') continue;
    if (line.kind === 'hunk') {
      wrap.append(h('div', { class: 'diff-hunk', text: line.text }));
      continue;
    }
    wrap.append(
      h(
        'div',
        { class: `diff-line ${line.kind}` },
        h('span', { class: 'ln', text: line.oldLine ?? '' }),
        h('span', { class: 'ln', text: line.newLine ?? '' }),
        h('span', { class: 'sign', text: line.kind === 'add' ? '+' : line.kind === 'del' ? '−' : ' ' }),
        h('span', { class: 'code', text: line.text }),
      ),
    );
  }
  return wrap;
}

function editPreview(edits: { oldText?: string; newText?: string }[]): HTMLElement {
  const wrap = h('div', { class: 'diff preview' });
  for (const e of edits) {
    for (const l of String(e.oldText ?? '').split('\n')) wrap.append(h('div', { class: 'diff-line del' }, h('span', { class: 'sign', text: '−' }), h('span', { class: 'code', text: l })));
    for (const l of String(e.newText ?? '').split('\n')) wrap.append(h('div', { class: 'diff-line add' }, h('span', { class: 'sign', text: '+' }), h('span', { class: 'code', text: l })));
    wrap.append(h('div', { class: 'diff-hunk', text: '' }));
  }
  return wrap;
}

// ---- live events -----------------------------------------------------------------------------------------
function onEvent(e: any) {
  switch (e.type) {
    case 'message_start':
      if (e.message?.role === 'assistant') live = newAssistant();
      else renderMessage(e.message);
      return;
    case 'message_update': {
      const ev = e.assistantMessageEvent ?? {};
      if (!live) live = newAssistant();
      const i = ev.contentIndex ?? 0;
      switch (ev.type) {
        case 'text_start':
          textBlock(live, i);
          return;
        case 'text_delta': {
          const b = live.blocks.get(i) ?? textBlock(live, i);
          b.raw += ev.delta ?? '';
          scheduleRender(b);
          return;
        }
        case 'text_end': {
          const b = live.blocks.get(i) ?? textBlock(live, i);
          if (typeof ev.content === 'string') b.raw = ev.content;
          b.pending = false;
          scheduleRender(b);
          return;
        }
        case 'thinking_start':
          thinkingBlock(live, i);
          return;
        case 'thinking_delta': {
          const b = live.blocks.get(i) ?? thinkingBlock(live, i);
          b.raw += ev.delta ?? '';
          scheduleRender(b);
          return;
        }
        case 'thinking_end': {
          const b = live.blocks.get(i) ?? thinkingBlock(live, i);
          if (typeof ev.content === 'string') b.raw = ev.content;
          b.pending = false;
          scheduleRender(b);
          return;
        }
        case 'toolcall_start': {
          const card = cards.get(ev.id) ?? new ToolCard(ev.id, ev.toolName);
          live.el.append(card.el);
          scrollToBottom();
          return;
        }
        case 'toolcall_end': {
          const tc = ev.toolCall;
          if (!tc) return;
          const card = cards.get(tc.id) ?? new ToolCard(tc.id, tc.name);
          if (!card.el.isConnected) live.el.append(card.el);
          card.setArgs(tc.arguments ?? {});
          scrollToBottom();
          return;
        }
      }
      return;
    }
    case 'message_end':
      if (e.message?.role === 'assistant') {
        fillAssistant(live ?? newAssistant(), e.message);
        live = undefined;
        scrollToBottom();
      }
      return;
    case 'tool_execution_start': {
      const card = cards.get(e.toolCallId) ?? new ToolCard(e.toolCallId, e.toolName);
      if (!card.el.isConnected) addToTranscript(card.el);
      if (e.args) card.setArgs(e.args);
      card.setRunning();
      return;
    }
    case 'tool_execution_update':
      cards.get(e.toolCallId)?.setRunning(e.partialResult);
      scrollToBottom();
      return;
    case 'tool_execution_end':
      cards.get(e.toolCallId)?.setResult(e.result, !!e.isError);
      scrollToBottom();
      return;
    case 'queue_update':
      renderQueue(e.steering ?? [], e.followUp ?? []);
      return;
    case 'compaction_start':
      notice(e.reason === 'manual' ? 'Compacting the conversation…' : 'Context is nearly full — compacting the conversation…', 'compaction');
      return;
    case 'compaction_end':
      if (e.result) notice(`Compacted: ${fmtTokens(e.result.tokensBefore)} → ~${fmtTokens(e.result.estimatedTokensAfter)} tokens`, 'compaction', e.result.summary);
      else if (!e.aborted) notice(`Compaction failed: ${e.errorMessage ?? 'unknown error'}`, 'error');
      return;
    case 'auto_retry_start':
      notice(`Retrying (${e.attempt}/${e.maxAttempts}) in ${Math.round((e.delayMs ?? 0) / 1000)}s — ${e.errorMessage ?? ''}`, 'retry');
      return;
    case 'auto_retry_end':
      if (!e.success) notice(`Gave up after retries: ${e.finalError ?? ''}`, 'error');
      return;
    case 'thinking_level_changed':
      S.thinking = e.level;
      renderPickers();
      return;
  }
}

function renderQueue(steering: string[], followUp: string[]) {
  const items = [...steering.map((t) => ({ t, k: 'Steer' })), ...followUp.map((t) => ({ t, k: 'After' }))];
  queueEl.classList.toggle('hidden', !items.length);
  queueEl.replaceChildren(
    h('div', { class: 'queue-head' }, h('span', { text: `Queued for Pi (${items.length})` }), h('button', { class: 'link', text: 'Take back', title: 'Remove queued messages and put them back in the box', onclick: () => post({ type: 'clearQueue' }) })),
    ...items.map((i) => h('div', { class: 'queue-item' }, h('span', { class: 'queue-kind', text: i.k }), h('span', { class: 'queue-text', text: i.t }))),
  );
}

// ---- pickers and meter ------------------------------------------------------------------------------------
function modelKey(m?: { provider?: string; id?: string }) {
  return m ? `${m.provider}/${m.id}` : '';
}
function renderPickers() {
  modelSel.replaceChildren();
  const byProvider = new Map<string, Model[]>();
  for (const m of S.models) byProvider.set(m.provider, [...(byProvider.get(m.provider) ?? []), m]);
  if (S.model && !S.models.some((m) => modelKey(m) === modelKey(S.model))) byProvider.set(S.model.provider, [S.model, ...(byProvider.get(S.model.provider) ?? [])]);
  for (const [prov, ms] of byProvider) {
    const group = byProvider.size > 1 ? h('optgroup', { label: prov }) : modelSel;
    for (const m of ms) group.append(h('option', { value: modelKey(m), text: m.name || m.id, selected: modelKey(m) === modelKey(S.model) }));
    if (group !== modelSel) modelSel.append(group);
  }
  modelSel.classList.toggle('hidden', !S.models.length && !S.model);
  modelSel.title = S.model ? `Model: ${S.model.provider}/${S.model.id}` : 'Model';
  thinkSel.replaceChildren(...S.levels.map((l) => h('option', { value: l, text: l === 'off' ? 'no thinking' : `think: ${l}`, selected: l === S.thinking })));
  thinkSel.classList.toggle('hidden', S.levels.length <= 1);
}
modelSel.addEventListener('change', () => {
  const m = S.models.find((x) => modelKey(x) === modelSel.value);
  if (m) post({ type: 'setModel', provider: m.provider, modelId: m.id });
});
thinkSel.addEventListener('change', () => post({ type: 'setThinking', level: thinkSel.value }));

function fmtTokens(n?: number | null) {
  if (n === null || n === undefined) return '?';
  return n >= 1_000_000 ? `${(n / 1_000_000).toFixed(1)}M` : n >= 1000 ? `${Math.round(n / 1000)}k` : String(n);
}
function renderStats(stats: any) {
  const cu = stats?.contextUsage;
  const pct = typeof cu?.percent === 'number' ? cu.percent : null;
  (meter.querySelector('.meter-fill') as HTMLElement).style.width = `${Math.min(100, pct ?? 0)}%`;
  meter.classList.toggle('warn', (pct ?? 0) >= 70);
  meter.classList.toggle('danger', (pct ?? 0) >= 90);
  const cost = typeof stats?.cost === 'number' && stats.cost > 0 ? ` ($${stats.cost.toFixed(stats.cost < 1 ? 3 : 2)})` : '';
  (meter.querySelector('.meter-text') as HTMLElement).textContent = pct === null ? (cu ? '—' : '') : `${Math.round(pct)}%${cost}`;
  meter.title = cu
    ? `Context: ${fmtTokens(cu.tokens)} of ${fmtTokens(cu.contextWindow)} tokens${pct !== null ? ` (${Math.round(pct)}%)` : ''}\n` +
      `Session: ${fmtTokens(stats.tokens?.total)} tokens${typeof stats.cost === 'number' ? `, $${stats.cost.toFixed(4)}` : ''}\nClick to compact`
    : '';
}
meter.addEventListener('click', () => post({ type: 'command', name: 'compact' }));

// ---- composer -------------------------------------------------------------------------------------------------
function autosize() {
  input.style.height = 'auto';
  input.style.height = Math.min(input.scrollHeight, window.innerHeight * 0.45) + 'px';
}
function setBusy(busy: boolean) {
  S.busy = busy;
  document.body.classList.toggle('busy', busy);
  updateSendButton();
}
function updateSendButton() {
  const hasText = !!input.value.trim() || S.images.length > 0;
  if (S.busy && !hasText) {
    sendBtn.replaceChildren(icon('debug-stop'));
    sendBtn.title = 'Stop Pi (Esc)';
    sendBtn.classList.add('stop');
  } else {
    sendBtn.replaceChildren(icon('send'));
    sendBtn.title = S.busy ? 'Steer: send now, Pi reads it after its current step (Enter)' : 'Send (Enter)';
    sendBtn.classList.remove('stop');
  }
  hint.classList.toggle('hidden', !(S.busy && hasText));
  hint.textContent = 'Enter: steer now, ⌥Enter: send after Pi finishes';
}

const CLIENT_COMMANDS = [
  { name: 'new', description: 'Start a new session' },
  { name: 'sessions', description: 'Resume an earlier session' },
  { name: 'compact', description: 'Summarise the conversation to free up context' },
  { name: 'name', description: 'Name this session' },
  { name: 'changes', description: 'Review the files Pi changed in the last run' },
  { name: 'export', description: 'Export the session as HTML' },
  { name: 'copy', description: 'Copy Pi’s last answer' },
  { name: 'restart', description: 'Restart Pi' },
];

function submit(mode?: 'steer' | 'followUp') {
  const text = input.value.trim();
  if (!text && !S.images.length) {
    if (S.busy) post({ type: 'abort' });
    return;
  }
  // Client-side commands.
  const cmd = /^\/(\w+)(?:\s+([\s\S]*))?$/.exec(text);
  if (cmd && CLIENT_COMMANDS.some((c) => c.name === cmd[1]) && !S.commands.some((c) => c.name === cmd[1])) {
    post({ type: 'command', name: cmd[1] === 'copy' ? 'copyLast' : cmd[1], arg: cmd[2]?.trim() || undefined });
  } else {
    post({ type: 'send', text, images: S.images.map(({ data, mimeType }) => ({ data, mimeType })), mode });
  }
  if (text && S.history[S.history.length - 1] !== text) S.history.push(text);
  S.historyPos = -1;
  input.value = '';
  S.images = [];
  renderAttachments();
  autosize();
  updateSendButton();
  saveState();
  scrollToBottom(true);
}

sendBtn.addEventListener('click', () => (S.busy && !input.value.trim() && !S.images.length ? post({ type: 'abort' }) : submit()));
input.addEventListener('input', () => {
  autosize();
  updateSendButton();
  updatePopup();
  saveState();
});
input.addEventListener('keydown', (e) => {
  if (popupKeys(e)) return;
  if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
    e.preventDefault();
    submit(e.altKey ? 'followUp' : undefined);
    return;
  }
  if (e.key === 'Escape' && S.busy) {
    e.preventDefault();
    post({ type: 'abort' });
    return;
  }
  // Prompt history in an empty (or untouched recalled) box.
  if ((e.key === 'ArrowUp' || e.key === 'ArrowDown') && !e.shiftKey && S.history.length) {
    const atStart = input.selectionStart === 0 && input.selectionEnd === 0;
    const recalled = S.historyPos >= 0 && input.value === S.history[S.historyPos];
    if (e.key === 'ArrowUp' && (input.value === '' || recalled) && (atStart || input.value === '' || recalled)) {
      e.preventDefault();
      S.historyPos = S.historyPos < 0 ? S.history.length - 1 : Math.max(0, S.historyPos - 1);
      input.value = S.history[S.historyPos];
      autosize();
      updateSendButton();
    } else if (e.key === 'ArrowDown' && recalled) {
      e.preventDefault();
      S.historyPos = S.historyPos + 1;
      input.value = S.historyPos < S.history.length ? S.history[S.historyPos] : '';
      if (S.historyPos >= S.history.length) S.historyPos = -1;
      autosize();
      updateSendButton();
    }
  }
});

// Pasted or dropped images.
function addImageFile(file: File) {
  if (!file.type.startsWith('image/')) return;
  const reader = new FileReader();
  reader.onload = () => {
    const url = String(reader.result);
    S.images.push({ data: url.slice(url.indexOf(',') + 1), mimeType: file.type, url });
    renderAttachments();
    updateSendButton();
  };
  reader.readAsDataURL(file);
}
input.addEventListener('paste', (e) => {
  const files = [...(e.clipboardData?.files ?? [])].filter((f) => f.type.startsWith('image/'));
  if (!files.length) return;
  e.preventDefault();
  files.forEach(addImageFile);
});
composer.addEventListener('dragover', (e) => e.preventDefault());
composer.addEventListener('drop', (e) => {
  const files = [...(e.dataTransfer?.files ?? [])];
  if (files.some((f) => f.type.startsWith('image/'))) {
    e.preventDefault();
    files.forEach(addImageFile);
  }
});
function renderAttachments() {
  attachments.classList.toggle('hidden', !S.images.length);
  const noImages = S.model && Array.isArray(S.model.input) && !S.model.input.includes('image');
  attachments.replaceChildren(
    ...S.images.map((img, i) =>
      h('div', { class: 'attachment' }, h('img', { src: img.url }), h('button', { title: 'Remove', onclick: () => (S.images.splice(i, 1), renderAttachments(), updateSendButton()) }, icon('close'))),
    ),
    noImages && S.images.length ? h('div', { class: 'attach-warn', text: `${S.model!.name ?? S.model!.id} can’t see images.` }) : '',
  );
}

// ---- autocomplete: /commands and @files ---------------------------------------------------------------------
interface Suggestion {
  label: string;
  detail?: string;
  insert: string;
  kind: string;
}
let suggestions: Suggestion[] = [];
let selected = 0;
let trigger: { start: number; end: number } | undefined;

function currentToken(): { kind: '/' | '@'; query: string; start: number; end: number } | undefined {
  const pos = input.selectionStart;
  if (pos !== input.selectionEnd) return undefined;
  const before = input.value.slice(0, pos);
  const slash = /^\/([\w:.-]*)$/.exec(before);
  if (slash) return { kind: '/', query: slash[1], start: 0, end: pos };
  const at = /(?:^|\s)@([^\s@]*)$/.exec(before);
  if (at) return { kind: '@', query: at[1], start: pos - at[1].length - 1, end: pos };
  return undefined;
}

function updatePopup() {
  const tok = currentToken();
  if (!tok) return closePopup();
  if (tok.kind === '/') {
    const all: Suggestion[] = [
      ...CLIENT_COMMANDS.map((c) => ({ label: `/${c.name}`, detail: c.description, insert: `/${c.name} `, kind: 'client' })),
      ...S.commands.map((c) => ({ label: `/${c.name}`, detail: c.description, insert: `/${c.name} `, kind: c.source ?? 'command' })),
    ];
    suggestions = filterFuzzy(all, tok.query, (s) => s.label.slice(1)).slice(0, 50);
  } else {
    if (!S.files) {
      post({ type: 'requestFiles' });
      S.files = [];
    }
    suggestions = filterFuzzy(
      S.files.map((f) => ({ label: f.split('/').pop() ?? f, detail: f, insert: `@${f} `, kind: 'file' })),
      tok.query,
      (s) => s.detail ?? s.label,
    ).slice(0, 50);
  }
  trigger = { start: tok.start, end: tok.end };
  selected = 0;
  renderPopup();
}
function renderPopup() {
  if (!suggestions.length) return closePopup();
  popup.classList.remove('hidden');
  popup.replaceChildren(
    ...suggestions.map((s, i) =>
      h(
        'div',
        {
          class: `popup-item${i === selected ? ' selected' : ''}`,
          role: 'option',
          onmousedown: (e: Event) => (e.preventDefault(), accept(i)),
        },
        icon(s.kind === 'file' ? 'file' : s.kind === 'skill' ? 'mortar-board' : s.kind === 'prompt' ? 'note' : s.kind === 'client' ? 'symbol-event' : 'terminal'),
        h('span', { class: 'popup-label', text: s.label }),
        s.detail ? h('span', { class: 'popup-detail', text: s.detail }) : '',
      ),
    ),
  );
  popup.children[selected]?.scrollIntoView({ block: 'nearest' });
}
function closePopup() {
  suggestions = [];
  trigger = undefined;
  popup.classList.add('hidden');
}
function accept(i: number) {
  const s = suggestions[i];
  if (!s || !trigger) return;
  input.value = input.value.slice(0, trigger.start) + s.insert + input.value.slice(trigger.end);
  const caret = trigger.start + s.insert.length;
  input.setSelectionRange(caret, caret);
  closePopup();
  input.focus();
  autosize();
  updateSendButton();
}
function popupKeys(e: KeyboardEvent): boolean {
  if (popup.classList.contains('hidden')) return false;
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault();
    selected = (selected + (e.key === 'ArrowDown' ? 1 : -1) + suggestions.length) % suggestions.length;
    renderPopup();
    return true;
  }
  if (e.key === 'Enter' || e.key === 'Tab') {
    e.preventDefault();
    accept(selected);
    return true;
  }
  if (e.key === 'Escape') {
    e.preventDefault();
    closePopup();
    return true;
  }
  return false;
}
input.addEventListener('blur', () => setTimeout(closePopup, 150));
input.addEventListener('click', updatePopup);

// ---- extension dialogs ------------------------------------------------------------------------------------------
function showDialog(req: any) {
  const respond = (r: Record<string, unknown>) => {
    post({ type: 'uiResponse', id: req.id, ...r });
    card.remove();
  };
  const head = h('div', { class: 'dialog-title' }, icon('question'), h('span', { text: req.title || 'Pi needs your input' }));
  const kids: Child[] = [head];
  if (req.message) kids.push(h('div', { class: 'dialog-message', text: req.message }));
  if (req.method === 'select') {
    const opts: string[] = Array.isArray(req.options) ? req.options : [];
    kids.push(h('div', { class: 'dialog-buttons column' }, ...opts.map((o, i) => h('button', { class: i === 0 ? 'primary' : 'secondary', text: o, onclick: () => respond({ value: o }) }))));
  } else if (req.method === 'confirm') {
    kids.push(h('div', { class: 'dialog-buttons' }, h('button', { class: 'primary', text: 'Yes', onclick: () => respond({ confirmed: true }) }), h('button', { class: 'secondary', text: 'No', onclick: () => respond({ confirmed: false }) })));
  } else {
    const field =
      req.method === 'editor'
        ? (h('textarea', { class: 'dialog-input', rows: '6' }) as HTMLTextAreaElement)
        : (h('input', { class: 'dialog-input', type: 'text', placeholder: req.placeholder ?? '' }) as HTMLInputElement);
    field.value = req.prefill ?? '';
    field.addEventListener('keydown', (e) => {
      if ((e as KeyboardEvent).key === 'Enter' && (req.method !== 'editor' || (e as KeyboardEvent).metaKey || (e as KeyboardEvent).ctrlKey)) {
        e.preventDefault();
        respond({ value: field.value });
      }
    });
    kids.push(field, h('div', { class: 'dialog-buttons' }, h('button', { class: 'primary', text: 'OK', onclick: () => respond({ value: field.value }) }), h('button', { class: 'secondary', text: 'Cancel', onclick: () => respond({ cancelled: true }) })));
    setTimeout(() => field.focus(), 0);
  }
  if (req.method === 'select') kids.push(h('div', { class: 'dialog-buttons' }, h('button', { class: 'link', text: 'Dismiss', onclick: () => respond({ cancelled: true }) })));
  const card = h('div', { class: 'dialog', dataset: { id: req.id } }, ...kids);
  dialogs.append(card);
  (card.querySelector('button.primary') as HTMLElement | null)?.focus();
}

// ---- clicks inside the transcript ------------------------------------------------------------------------------
transcript.addEventListener('click', (e) => {
  const t = e.target as HTMLElement;
  const link = t.closest('a.md-link') as HTMLElement | null;
  if (link) {
    e.preventDefault();
    post({ type: 'openLink', href: link.dataset.href });
    return;
  }
  const p = t.closest('code.maybe-path') as HTMLElement | null;
  if (p) {
    const m = /^(.*?)(?::(\d+)(?:-\d+)?)?$/.exec(p.dataset.path ?? '')!;
    post({ type: 'openFile', path: m[1], line: m[2] ? Number(m[2]) : undefined });
    return;
  }
  const cp = t.closest('.code-copy') as HTMLElement | null;
  if (cp) {
    const code = cp.parentElement?.querySelector('pre code') ?? cp.parentElement?.querySelector('pre');
    if (code) copy((code as HTMLElement).innerText);
    cp.classList.add('copied');
    setTimeout(() => cp.classList.remove('copied'), 1200);
  }
});
function copy(text: string) {
  void navigator.clipboard.writeText(text);
}

function showToast(text: string) {
  toast.textContent = text;
  toast.classList.remove('hidden');
  clearTimeout((showToast as any).t);
  (showToast as any).t = setTimeout(() => toast.classList.add('hidden'), 5000);
}

// ---- messages from the extension ----------------------------------------------------------------------------------
window.addEventListener('message', (ev) => {
  const m = ev.data;
  switch (m.t) {
    case 'history':
      transcript.replaceChildren();
      cards.clear();
      live = undefined;
      S.userCount = 0;
      S.cwd = m.cwd ?? S.cwd;
      for (const msg of m.messages ?? []) renderMessage(msg);
      if (!transcript.childElementCount) transcript.append(empty);
      scrollToBottom(true);
      return;
    case 'event':
      onEvent(m.e);
      return;
    case 'state':
      if (m.state?.model) S.model = m.state.model;
      if (m.state?.thinkingLevel) S.thinking = m.state.thinkingLevel;
      if (m.models) S.models = m.models;
      renderPickers();
      renderAttachments();
      return;
    case 'levels':
      S.levels = m.levels?.length ? m.levels : ['off'];
      renderPickers();
      return;
    case 'stats':
      renderStats(m.stats);
      return;
    case 'commands':
      S.commands = m.commands ?? [];
      return;
    case 'busy':
      setBusy(!!m.busy);
      if (!m.busy) renderQueue([], []);
      return;
    case 'status':
      if (m.state === 'stopped') {
        banner.classList.remove('hidden');
        banner.replaceChildren(icon('warning'), h('span', { text: m.detail || 'Pi stopped.' }), h('button', { class: 'link', text: 'Restart', onclick: () => post({ type: 'command', name: 'restart' }) }));
        setBusy(false);
      } else if (m.state === 'starting') {
        banner.classList.remove('hidden');
        banner.replaceChildren(icon('loading', 'codicon-modifier-spin'), h('span', { text: 'Starting Pi…' }));
      } else {
        banner.classList.add('hidden');
      }
      return;
    case 'snapshot': {
      const card = cards.get(m.callId);
      if (card) {
        card.canDiff = true;
        card.file = m.path;
        card.renderHead();
      }
      return;
    }
    case 'reverted': {
      const card = m.callId ? cards.get(m.callId) : undefined;
      if (card) {
        card.reverted = true;
        card.renderHead();
      }
      return;
    }
    case 'ui':
      showDialog(m.req);
      return;
    case 'uiDone':
      dialogs.querySelector(`[data-id="${CSS.escape(m.id)}"]`)?.remove();
      return;
    case 'extStatus':
      statusLine.replaceChildren(...(m.items ?? []).map((i: any) => h('span', { class: 'ext-status-item', title: i.key, text: i.text })));
      return;
    case 'widgets':
      widgetsAbove.replaceChildren(...(m.widgets ?? []).map((w: any) => h('pre', { class: 'widget', title: w.key, text: w.lines.join('\n') })));
      return;
    case 'editorText':
      if (m.append && input.value.trim()) input.value = input.value.replace(/\s*$/, '\n\n') + m.text;
      else input.value = m.text;
      autosize();
      updateSendButton();
      input.focus();
      input.setSelectionRange(input.value.length, input.value.length);
      saveState();
      return;
    case 'files':
      S.files = m.files ?? [];
      updatePopup();
      return;
    case 'notice':
      notice(m.text);
      return;
    case 'toast':
      showToast(m.text);
      return;
    case 'error':
      notice(m.message, 'error');
      return;
  }
});

autosize();
updateSendButton();
post({ type: 'ready' });
