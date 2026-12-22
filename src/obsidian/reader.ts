// The Obsidian editor: a custom editor over .md files that works like Obsidian's Live Preview —
// one view, rendered, editable (CodeMirror in the webview). Cmd/Ctrl+E (or the header's code
// button) flips to VS Code's plain text editor and back. Edits go to the real TextDocument.
import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { addon } from './addon';
import { NoteRenderer } from './markdown/render';
import { extractSection } from './markdown/source';
import { SpellChecker, SpellLanguage } from './spell';
import { Vault, isMarkdownFile, noteName } from './vault';
import { Vaults } from './vaults';
import { Counts, ReaderCounts } from './wordcountStatus';
import { openLink } from '../browser';
import { CSP_LOCKDOWN, cspNonce } from '../webview';

export const VIEW_TYPE = 'rt4vsc.markdown.editor';
const FOLDS_KEY = 'obsidian.folds';

interface Change {
  from: number;
  to: number;
  fromLine: number;
  fromCh: number;
  toLine: number;
  toCh: number;
  insert: string;
}

type FromWebview =
  | { type: 'ready' }
  | { type: 'open'; file?: string; href?: string; sub?: string; newTab?: boolean }
  | { type: 'change'; seq?: number; changes: Change[] }
  | { type: 'recovered'; text: string; at: number }
  | { type: 'folds'; lines: number[] }
  | { type: 'need'; parts: { key: string; src: string; inline: boolean }[]; links: string[] }
  | { type: 'undo' | 'redo' | 'save' | 'source' }
  | { type: 'spellCheck'; words: string[] }
  | { type: 'spellSuggest'; id: number; word: string }
  | { type: 'spellAdd'; word: string }
  | { type: `addon:${string}`; [key: string]: unknown }
  | { type: 'spellAllWords'; counts: Record<string, number> }
  | { type: 'command'; id: string }
  | ({ type: 'counts' } & Counts)
  | { type: 'setWidth'; width: number | null }
  | { type: 'tag'; tag: string }
  | { type: 'external'; href: string }
  | { type: 'hover'; id: number; file: string; sub?: string }
  | { type: 'topLine'; line: number }
  | { type: 'back' | 'forward' };

interface Reader {
  document: vscode.TextDocument;
  panel: vscode.WebviewPanel;
  vault: Vault;
  renderer: NoteRenderer;
  deps: Set<string>;
  topLine: number;
  ready: boolean;
  /** The text the webview's editor holds (LF line endings), as far as the host knows. */
  mirror: string;
  /** Edits from the webview being applied; the document is mid-update while this is > 0. */
  applying: number;
  queue: Promise<void>;
  /** Word counts the webview last reported. */
  counts?: Counts;
  post(msg: unknown): void;
}

const isAddonMessage = (m: FromWebview): m is Extract<FromWebview, { type: `addon:${string}` }> => m.type.startsWith('addon:');

const lf = (s: string) => s.replace(/\r\n/g, '\n');

interface History {
  back: vscode.Uri[];
  forward: vscode.Uri[];
}

/** Where a newly shown reader should scroll to: a source line, or a #heading / #^block. */
type ScrollTarget = { line: number } | { sub: string };

export class ReaderProvider implements vscode.CustomTextEditorProvider, ReaderCounts {
  /** Called when the active reader's word counts change (the status bar listens). */
  onCountsChanged: (() => void) | undefined;
  private readonly readers = new Set<Reader>();
  private readonly history = new Map<number, History>();
  private readonly pendingScroll = new Map<string, ScrollTarget>();
  /** Notes the user flipped to the text editor; the auto-open must leave those alone. */
  readonly sourceMode = new Set<string>();
  private readonly spell: SpellChecker;

  constructor(
    private readonly context: vscode.ExtensionContext,
    private readonly vaults: Vaults,
  ) {
    this.spell = new SpellChecker(vscode.Uri.joinPath(context.extensionUri, 'dist', 'obsidian', 'dict').fsPath, [
      vscode.Uri.joinPath(context.extensionUri, 'media', 'obsidian', 'dict', 'technical.txt').fsPath,
      ...(addon?.wordLists?.(context) ?? []),
    ]);
    this.spell.setUserWords(this.cfg().get<string[]>('spellcheckWords', []));
    context.subscriptions.push(
      vscode.workspace.onDidChangeTextDocument((e) => {
        if (e.contentChanges.length === 0) return;
        for (const r of this.readers) {
          if (r.document === e.document) {
            if (r.applying === 0) this.syncText(r);
          } else if (r.deps.has(e.document.uri.fsPath)) {
            r.post({ type: 'invalidate', parts: true });
          }
        }
      }),
      vaults.onDidChange((c) => {
        for (const r of this.readers) {
          if (r.vault !== c.vault) continue;
          if (c.kind !== 'change') r.post({ type: 'invalidate', parts: true, links: true });
          else if (r.deps.has(c.file)) r.post({ type: 'invalidate', parts: true });
        }
      }),
      vscode.workspace.onDidChangeConfiguration((e) => {
        if (!e.affectsConfiguration('rt4vsc.markdown')) return;
        const words = e.affectsConfiguration('rt4vsc.markdown.spellcheckWords');
        if (words) this.spell.setUserWords(this.cfg().get<string[]>('spellcheckWords', []));
        const spell = words || e.affectsConfiguration('rt4vsc.markdown.spellcheck');
        for (const r of this.readers) {
          r.post({ type: 'settings', settings: this.settings() });
          if (spell) r.post({ type: 'spellReset', enabled: this.spellLanguage() !== undefined });
        }
      }),
    );
  }

  /** What the private add-on, if there is one, can see of the open editors. */
  readonly forAddon = {
    views: () => this.readers.values(),
    spellCheckOn: () => this.spellLanguage() !== undefined,
  };

  activeCounts() {
    const r = this.activeReader();
    return r && { counts: r.counts, uri: r.document.uri, scrollTo: (line: number) => r.post({ type: 'scrollTo', line }) };
  }

  /** The reader in the active tab, if the active tab is one. */
  activeReader(): Reader | undefined {
    for (const r of this.readers) if (r.panel.active) return r;
    return undefined;
  }

  resolveCustomTextEditor(document: vscode.TextDocument, panel: vscode.WebviewPanel): void {
    const file = document.uri.fsPath;
    const vault = this.vaults.forFileOrFolder(file);
    const webview = panel.webview;
    const ext = this.context.extensionUri;
    webview.options = {
      enableScripts: true,
      localResourceRoots: [
        vscode.Uri.joinPath(ext, 'media', 'obsidian'),
        vscode.Uri.joinPath(ext, 'media', 'shared'),
        vscode.Uri.joinPath(ext, 'dist', 'obsidian'),
        vscode.Uri.file(vault.root),
      ],
    };
    const renderer = new NoteRenderer({
      resolve: (link, from) => vault.resolve(link, from),
      read: (f) => (f === file ? document.getText() : this.vaults.read(f)),
      resourceUrl: (f) => webview.asWebviewUri(vscode.Uri.file(f)).toString(),
    });

    const reader: Reader = {
      document,
      panel,
      vault,
      renderer,
      deps: new Set(),
      topLine: 0,
      ready: false,
      mirror: lf(document.getText()),
      applying: 0,
      queue: Promise.resolve(),
      post: (msg) => void webview.postMessage(msg),
    };
    this.readers.add(reader);
    webview.html = this.shell(webview);

    const subs = [
      webview.onDidReceiveMessage((m: FromWebview) => this.onMessage(reader, m)),
      panel.onDidChangeViewState(() => {
        if (panel.active) this.sendNav(reader);
        this.onCountsChanged?.();
      }),
    ];
    panel.onDidDispose(() => {
      this.readers.delete(reader);
      subs.forEach((s) => s.dispose());
    });
  }

  private cfg(): vscode.WorkspaceConfiguration {
    return vscode.workspace.getConfiguration('rt4vsc.markdown');
  }

  private settings() {
    const cfg = this.cfg();
    return {
      readableLineLength: cfg.get<boolean>('readableLineLength', true),
      lineWidth: cfg.get<number>('lineWidth', 700),
      fontSize: cfg.get<number>('fontSize', 16),
      lineNumbers: cfg.get<boolean>('lineNumbers', false),
      ribbon: cfg.get<boolean>('ribbon', true),
      autocorrect: {
        enabled: cfg.get<boolean>('autocorrect.enabled', true),
        doubleSpaces: cfg.get<boolean>('autocorrect.doubleSpaces', true),
        words: Object.fromEntries(
          Object.entries(cfg.get<Record<string, string>>('autocorrect.words', {})).map(([k, v]) => [k.toLowerCase(), String(v)]),
        ),
      },
    };
  }

  private spellLanguage(): SpellLanguage | undefined {
    const v = this.cfg().get<string>('spellcheck', 'en');
    return v === 'en' || v === 'en-GB' || v === 'en-US' ? v : undefined;
  }

  // ---- Fix all spelling --------------------------------------------------------------------------
  /** Asks the active reader for its words; the answer comes back as 'spellAllWords'. */
  requestFixAllSpelling(): void {
    const r = this.activeReader();
    if (!r) {
      void vscode.window.showInformationMessage('Fix All Spelling works in Markdown (RT4VSC).');
      return;
    }
    if (!this.spellLanguage()) {
      void vscode.window.showInformationMessage('Spell checking is off (rt4vsc.markdown.spellcheck).');
      return;
    }
    r.post({ type: 'spellAll' });
  }

  private async fixAllSpelling(reader: Reader, counts: Record<string, number>): Promise<void> {
    const lang = this.spellLanguage();
    if (!lang) return;
    const bad = this.spell.misspelled(lang, Object.keys(counts));
    if (!bad.length) {
      void vscode.window.showInformationMessage('No spelling mistakes in this note.');
      return;
    }
    type Item = vscode.QuickPickItem & { word: string; fix: string };
    const items: Item[] = [];
    const stuck: string[] = [];
    for (const word of bad.sort((a, b) => a.localeCompare(b))) {
      const [fix, ...others] = this.spell.suggest(lang, word);
      if (!fix) {
        stuck.push(word);
        continue;
      }
      const n = counts[word];
      items.push({ word, fix, label: `${word} → ${fix}`, description: n > 1 ? `${n}×` : '', detail: others.length ? `also: ${others.slice(0, 4).join(', ')}` : undefined, picked: true });
    }
    if (!items.length) {
      void vscode.window.showInformationMessage(`No suggestions for: ${stuck.join(', ')}.`);
      return;
    }
    const picks = await vscode.window.showQuickPick(items, {
      canPickMany: true,
      title: `Fix All Spelling: ${items.length} word${items.length === 1 ? '' : 's'}${stuck.length ? ` (no suggestion for ${stuck.length}: ${stuck.slice(0, 5).join(', ')}${stuck.length > 5 ? '…' : ''})` : ''}`,
      placeHolder: 'Untick any you want to keep as they are, then press Enter',
      matchOnDetail: true,
    });
    if (!picks?.length) return;
    reader.post({ type: 'spellReplace', fixes: Object.fromEntries(picks.map((p) => [p.word, p.fix])) });
  }

  private header(reader: Reader): { title: string; folder: string } {
    const file = reader.document.uri.fsPath;
    const rel = path.relative(reader.vault.root, path.dirname(file));
    return { title: noteName(file), folder: rel && !rel.startsWith('..') ? rel.split(path.sep).join(' / ') : '' };
  }

  /** Sends the document to the webview if it differs from what the view already has. */
  private syncText(reader: Reader): void {
    const text = lf(reader.document.getText());
    if (text === reader.mirror) return;
    reader.mirror = text;
    reader.post({ type: 'text', text });
  }

  /** Applies edits from the webview in order; each was made against the previous result. The
   * webview keeps its own copy until we acknowledge `seq`, so a dead extension host can't lose text. */
  private applyChanges(reader: Reader, changes: Change[], seq?: number): void {
    this.enqueue(reader, async () => {
      const doc = reader.document;
      const edit = new vscode.WorkspaceEdit();
      for (const c of changes) edit.replace(doc.uri, new vscode.Range(c.fromLine, c.fromCh, c.toLine, c.toCh), c.insert);
      let m = reader.mirror;
      for (const c of [...changes].sort((a, b) => b.from - a.from)) m = m.slice(0, c.from) + c.insert + m.slice(c.to);
      reader.mirror = m;
      reader.applying++;
      try {
        const ok = await vscode.workspace.applyEdit(edit);
        if (seq !== undefined) reader.post(ok ? { type: 'ack', seq } : { type: 'ack', seq, ok: false, error: 'the edit was rejected' });
      } catch (e) {
        if (seq !== undefined) reader.post({ type: 'ack', seq, ok: false, error: e instanceof Error ? e.message : String(e) });
        throw e;
      } finally {
        reader.applying--;
      }
    });
  }

  /** Runs after every queued edit; afterwards, makes sure the view matches the document. */
  private enqueue(reader: Reader, job: () => Promise<unknown>): void {
    reader.queue = reader.queue
      .then(job)
      .catch((e) => console.error('[RT4VSC] obsidian edit failed', e))
      .then(() => {
        if (reader.applying === 0) this.syncText(reader);
      });
  }

  /** Folded lines per note (by URI), kept per workspace like Obsidian keeps them per vault. */
  private folds(): Record<string, number[]> {
    return this.context.workspaceState.get<Record<string, number[]>>(FOLDS_KEY) ?? {};
  }

  /** Unsaved text from before a reload, for a note that has changed since: show it beside the note
   * rather than overwrite anything, and let the user merge. */
  private async showRecovered(reader: Reader, text: string, at: number): Promise<void> {
    const doc = await vscode.workspace.openTextDocument({ language: 'markdown', content: text });
    await vscode.window.showTextDocument(doc, { viewColumn: vscode.ViewColumn.Beside, preview: false });
    const name = noteName(reader.document.uri.fsPath);
    const when = new Date(at).toLocaleString();
    const pick = await vscode.window.showWarningMessage(
      `"${name}" had edits from ${when} that were never saved, and the note has changed since. They're open beside it so you can copy back what you need.`,
      'Compare with Note',
    );
    if (pick === 'Compare with Note') {
      await vscode.commands.executeCommand('vscode.diff', reader.document.uri, doc.uri, `${name} ↔ recovered edits`);
    }
  }

  private sendNav(reader: Reader): void {
    const h = this.historyFor(reader.panel.viewColumn);
    reader.post({ type: 'nav', canBack: h.back.length > 0, canForward: h.forward.length > 0 });
  }

  /** Turns a #heading / #^block target into a source line. */
  private toLine(reader: Reader, target: ScrollTarget): number | undefined {
    if ('line' in target) return target.line;
    return extractSection(reader.document.getText(), target.sub)?.startLine;
  }

  private async onMessage(reader: Reader, m: FromWebview): Promise<void> {
    if (isAddonMessage(m)) return addon?.onMessage(reader, m);
    switch (m.type) {
      case 'ready': {
        reader.ready = true;
        const key = reader.document.uri.toString();
        const scroll = this.pendingScroll.get(key);
        this.pendingScroll.delete(key);
        reader.mirror = lf(reader.document.getText());
        reader.post({
          type: 'init',
          text: reader.mirror,
          ...this.header(reader),
          settings: this.settings(),
          scroll: scroll && this.toLine(reader, scroll),
          focus: reader.panel.active,
          folds: this.folds()[key] ?? [],
        });
        if (!this.spellLanguage()) reader.post({ type: 'spellReset', enabled: false });
        addon?.viewReady(reader);
        this.sendNav(reader);
        return;
      }
      case 'spellCheck': {
        const lang = this.spellLanguage();
        if (!lang) return;
        let bad: string[] = [];
        try {
          bad = this.spell.misspelled(lang, m.words);
        } catch (e) {
          console.error('[RT4VSC] spell check failed', e);
        }
        const badSet = new Set(bad);
        reader.post({ type: 'spellAnswer', bad, ok: m.words.filter((w) => !badSet.has(w)) });
        return;
      }
      case 'spellSuggest': {
        const lang = this.spellLanguage();
        let suggestions: string[] = [];
        try {
          if (lang) suggestions = this.spell.suggest(lang, m.word);
        } catch (e) {
          console.error('[RT4VSC] spell suggest failed', e);
        }
        reader.post({ type: 'spellSuggestions', id: m.id, suggestions });
        return;
      }
      case 'spellAdd': {
        const words = this.cfg().get<string[]>('spellcheckWords', []);
        if (!words.includes(m.word)) {
          await this.cfg().update('spellcheckWords', [...words, m.word].sort((a, b) => a.localeCompare(b)), vscode.ConfigurationTarget.Global);
        }
        return;
      }
      case 'command': {
        // The ribbon's tool buttons; only these commands can be run from the webview.
        const allowed = ['rt4vsc.markdown.fixAllSpelling', 'rt4vsc.markdown.removeDoubleSpaces', 'rt4vsc.markdown.export'];
        if (allowed.includes(m.id)) await vscode.commands.executeCommand(m.id, m.id === 'rt4vsc.markdown.export' ? reader.document.uri : undefined);
        return;
      }
      case 'spellAllWords':
        return this.fixAllSpelling(reader, m.counts);
      case 'counts': {
        const { type: _t, ...counts } = m;
        reader.counts = counts;
        if (reader.panel.active) this.onCountsChanged?.();
        return;
      }
      case 'setWidth':
        await this.cfg().update('lineWidth', m.width ?? undefined, vscode.ConfigurationTarget.Global);
        return;
      case 'change':
        return this.applyChanges(reader, m.changes, m.seq);
      case 'recovered':
        return this.showRecovered(reader, m.text, m.at);
      case 'folds': {
        const all = { ...this.folds() };
        const key = reader.document.uri.toString();
        if (m.lines.length) all[key] = m.lines.slice(0, 500);
        else delete all[key];
        await this.context.workspaceState.update(FOLDS_KEY, all);
        return;
      }
      case 'undo':
      case 'redo':
        return this.enqueue(reader, () => Promise.resolve(vscode.commands.executeCommand(m.type)));
      case 'save':
        return this.enqueue(reader, () => Promise.resolve(reader.document.save()));
      case 'source':
        return this.toEditor(reader.document.uri, reader.panel.viewColumn, reader.topLine);
      case 'need': {
        const file = reader.document.uri.fsPath;
        const html: Record<string, string> = {};
        for (const p of m.parts) {
          try {
            const out = reader.renderer.part(p.src, file, p.inline);
            out.deps.forEach((d) => reader.deps.add(d));
            html[p.key] = out.html;
          } catch (e) {
            html[p.key] = `<span class="render-error">${String(e).replace(/</g, '&lt;')}</span>`;
          }
        }
        const links: Record<string, string | null> = {};
        for (const l of m.links) links[l] = reader.vault.resolve(l, file) ?? null;
        reader.post({ type: 'have', html, links });
        return;
      }
      case 'open':
        return this.follow(reader, m);
      case 'tag':
        return void vscode.commands.executeCommand('workbench.action.findInFiles', {
          query: m.tag,
          filesToInclude: reader.vault.root,
          triggerSearch: true,
          isRegex: false,
          matchWholeWord: false,
        });
      case 'external':
        return void openLink(m.href);
      case 'hover': {
        let html: string;
        try {
          html = isMarkdownFile(m.file) ? reader.renderer.preview(m.file, m.sub) : '';
        } catch (e) {
          html = `<p>${String(e)}</p>`;
        }
        reader.post({ type: 'hover', id: m.id, html });
        return;
      }
      case 'topLine':
        reader.topLine = m.line;
        return;
      case 'back':
        return this.goBack(reader);
      case 'forward':
        return this.goForward(reader);
    }
  }

  private async follow(reader: Reader, m: Extract<FromWebview, { type: 'open' }>): Promise<void> {
    if (m.file) {
      if (!fs.existsSync(m.file)) {
        void vscode.window.showWarningMessage(`${path.basename(m.file)} no longer exists.`);
        return;
      }
      return this.navigate(reader, vscode.Uri.file(m.file), m.sub, !!m.newTab);
    }
    const [name, ...rest] = (m.href ?? '').split('#');
    const sub = m.sub ?? (rest.join('#') || undefined);
    if (!name.trim()) {
      if (sub) return this.navigate(reader, reader.document.uri, sub, false);
      return;
    }
    // Links the webview couldn't resolve itself (markdown links, links not looked up yet).
    const found = reader.vault.resolve(name.trim(), reader.document.uri.fsPath);
    if (found) return this.navigate(reader, vscode.Uri.file(found), sub, !!m.newTab);
    // Unresolved: create the note at the vault root (Obsidian's default) and open it for editing.
    const target = reader.vault.newNotePath(name.trim());
    if (!reader.vault.contains(target)) return;
    await fs.promises.mkdir(path.dirname(target), { recursive: true });
    if (!fs.existsSync(target)) await fs.promises.writeFile(target, '');
    reader.vault.invalidate();
    const uri = vscode.Uri.file(target);
    if (m.newTab) {
      await this.showReader(uri, reader.panel.viewColumn);
      return;
    }
    this.pushHistory(reader);
    await this.replace(reader, uri);
  }

  /** Open a note in the reader: in place (with history) or in a new tab. */
  async navigate(reader: Reader, target: vscode.Uri, sub: string | undefined, newTab: boolean): Promise<void> {
    if (!isMarkdownFile(target.fsPath)) {
      await vscode.commands.executeCommand('vscode.open', target, { viewColumn: reader.panel.viewColumn, preview: false });
      return;
    }
    if (target.toString() === reader.document.uri.toString()) {
      if (sub) {
        const line = this.toLine(reader, { sub });
        if (line !== undefined) reader.post({ type: 'scrollTo', line });
      }
      return;
    }
    if (sub) this.pendingScroll.set(target.toString(), { sub });
    if (newTab) {
      await this.showReader(target, reader.panel.viewColumn);
      return;
    }
    this.pushHistory(reader);
    await this.replace(reader, target);
  }

  private pushHistory(reader: Reader): void {
    const h = this.historyFor(reader.panel.viewColumn);
    h.back.push(reader.document.uri);
    if (h.back.length > 100) h.back.shift();
    h.forward = [];
  }

  async goBack(reader: Reader): Promise<void> {
    const h = this.historyFor(reader.panel.viewColumn);
    const target = popExisting(h.back);
    if (!target) return;
    h.forward.push(reader.document.uri);
    await this.replace(reader, target);
  }

  async goForward(reader: Reader): Promise<void> {
    const h = this.historyFor(reader.panel.viewColumn);
    const target = popExisting(h.forward);
    if (!target) return;
    h.back.push(reader.document.uri);
    await this.replace(reader, target);
  }

  private async replace(reader: Reader, target: vscode.Uri): Promise<void> {
    const column = reader.panel.viewColumn;
    await this.showReader(target, column);
    if (target.toString() !== reader.document.uri.toString()) await closeTabs(reader.document.uri, column, 'reader');
  }

  async showReader(uri: vscode.Uri, viewColumn: vscode.ViewColumn | undefined, options: { preview?: boolean; preserveFocus?: boolean } = {}): Promise<void> {
    this.sourceMode.delete(uri.toString());
    await vscode.commands.executeCommand('vscode.openWith', uri, VIEW_TYPE, {
      viewColumn: viewColumn ?? vscode.ViewColumn.Active,
      preview: options.preview ?? false,
      preserveFocus: options.preserveFocus ?? false,
    });
    // Already-open readers don't send 'ready' again, so hand them the scroll target directly.
    const key = uri.toString();
    const scroll = this.pendingScroll.get(key);
    if (scroll) {
      const open = [...this.readers].find((r) => r.ready && r.document.uri.toString() === key && r.panel.viewColumn === viewColumn);
      if (open) {
        this.pendingScroll.delete(key);
        const line = this.toLine(open, scroll);
        if (line !== undefined) open.post({ type: 'scrollTo', line });
      }
    }
  }

  setPendingScroll(uri: vscode.Uri, target: ScrollTarget): void {
    this.pendingScroll.set(uri.toString(), target);
  }

  private async showEditor(uri: vscode.Uri, viewColumn: vscode.ViewColumn | undefined, line?: number): Promise<vscode.TextEditor> {
    this.sourceMode.add(uri.toString());
    const doc = await vscode.workspace.openTextDocument(uri);
    const editor = await vscode.window.showTextDocument(doc, { viewColumn, preview: false });
    if (line !== undefined && line > 0) {
      const pos = new vscode.Position(Math.min(line, doc.lineCount - 1), 0);
      editor.selection = new vscode.Selection(pos, pos);
      editor.revealRange(new vscode.Range(pos, pos), vscode.TextEditorRevealType.AtTop);
    }
    return editor;
  }

  /** Reader → text editor, at the same place in the note. */
  async toEditor(uri: vscode.Uri, viewColumn: vscode.ViewColumn | undefined, line?: number): Promise<void> {
    await this.showEditor(uri, viewColumn, line);
    await closeTabs(uri, viewColumn, 'reader');
  }

  /** Text editor → reader, at the same place in the note. */
  async toReader(editor: vscode.TextEditor): Promise<void> {
    const uri = editor.document.uri;
    const column = editor.viewColumn;
    const line = editor.visibleRanges[0]?.start.line ?? 0;
    this.pendingScroll.set(uri.toString(), { line });
    await this.showReader(uri, column);
    await closeTabs(uri, column, 'text');
  }

  private historyFor(column: vscode.ViewColumn | undefined): History {
    const key = column ?? 0;
    let h = this.history.get(key);
    if (!h) this.history.set(key, (h = { back: [], forward: [] }));
    return h;
  }

  private shell(webview: vscode.Webview): string {
    const ext = this.context.extensionUri;
    const uri = (...p: string[]) => webview.asWebviewUri(vscode.Uri.joinPath(ext, ...p)).toString();
    const nonce = cspNonce();
    const csp = [
      "default-src 'none'",
      ...CSP_LOCKDOWN,
      `img-src ${webview.cspSource} https: http: data: blob:`,
      `media-src ${webview.cspSource} https: data: blob:`,
      `style-src ${webview.cspSource} 'unsafe-inline'`,
      `font-src ${webview.cspSource} data:`,
      `script-src 'nonce-${nonce}'`,
    ].join('; ');
    return `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="${csp}">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<link rel="stylesheet" href="${uri('dist', 'obsidian', 'katex', 'katex.min.css')}">
<link rel="stylesheet" href="${uri('media', 'shared', 'theme.css')}">
<link rel="stylesheet" href="${uri('media', 'obsidian', 'reader.css')}">
</head>
<body class="obsidian-reader">
<div class="view-header">
  <div class="view-header-nav-buttons">
    <button class="clickable-icon" id="nav-back" aria-label="Navigate back" disabled></button>
    <button class="clickable-icon" id="nav-forward" aria-label="Navigate forward" disabled></button>
  </div>
  <div class="view-header-title-container"><span class="view-header-breadcrumb" id="breadcrumb"></span><span class="view-header-title" id="title"></span></div>
  <div class="view-actions">
    <button class="clickable-icon" id="source" aria-label="Open in text editor (${process.platform === 'darwin' ? '⌘' : 'Ctrl+'}E)" title="Open in text editor (${process.platform === 'darwin' ? '⌘' : 'Ctrl+'}E)"></button>
  </div>
</div>
<div class="markdown-source-view">
  <div class="markdown-source-sizer">
    <div class="inline-title" id="edit-title"></div>
    <div id="editor"></div>
  </div>
</div>
<script nonce="${nonce}" src="${uri('media', 'obsidian', 'reader.js')}" data-mermaid="${uri('dist', 'obsidian', 'mermaid.min.js')}"></script>
<script nonce="${nonce}" src="${uri('dist', 'obsidian', 'editor.js')}"></script>
</body>
</html>`;
  }
}

function popExisting(stack: vscode.Uri[]): vscode.Uri | undefined {
  while (stack.length) {
    const uri = stack.pop()!;
    if (fs.existsSync(uri.fsPath)) return uri;
  }
  return undefined;
}

/** Closes this note's reader or text tabs in one editor group. */
export async function closeTabs(uri: vscode.Uri, viewColumn: vscode.ViewColumn | undefined, kind: 'reader' | 'text'): Promise<void> {
  const key = uri.toString();
  const tabs = vscode.window.tabGroups.all
    .filter((g) => viewColumn === undefined || g.viewColumn === viewColumn)
    .flatMap((g) => g.tabs)
    .filter((t) =>
      kind === 'reader'
        ? t.input instanceof vscode.TabInputCustom && t.input.viewType === VIEW_TYPE && t.input.uri.toString() === key
        : t.input instanceof vscode.TabInputText && t.input.uri.toString() === key,
    );
  if (tabs.length) {
    try {
      await vscode.window.tabGroups.close(tabs, true);
    } catch {
      /* already gone */
    }
  }
}
