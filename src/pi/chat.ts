// The Pi chat view (secondary sidebar). Runs `pi --mode rpc`, relays its events to the webview, and
// connects it to VS Code: sessions, model/thinking pickers, extension dialogs, diffs of Pi's edits.
import * as path from 'path';
import * as vscode from 'vscode';
import { PiProcess, PiRecord } from './rpc';
import { listSessions } from './sessions';
import { Snapshots } from './snapshots';
import { openLink } from '../browser';
import { CSP_LOCKDOWN, cspNonce } from '../webview';

export const VIEW_ID = 'rt4vsc.pi.chat';

const ANSI = /\u001b\[[0-9;?]*[ -/]*[@-~]/g;
const stripAnsi = (s: string) => s.replace(ANSI, '');

/** Tools whose `path` argument names a file they change. */
const MUTATING_TOOLS = new Set(['edit', 'write']);

type FromWebview =
  | { type: 'ready' }
  | { type: 'send'; text: string; images?: { data: string; mimeType: string }[]; mode?: 'steer' | 'followUp' }
  | { type: 'abort' }
  | { type: 'clearQueue' }
  | { type: 'setModel'; provider: string; modelId: string }
  | { type: 'setThinking'; level: string }
  | { type: 'command'; name: string; arg?: string }
  | { type: 'openFile'; path: string; line?: number }
  | { type: 'openLink'; href: string }
  | { type: 'diff'; callId?: string; path: string }
  | { type: 'revert'; callId?: string; path: string }
  | { type: 'uiResponse'; id: string; value?: string; confirmed?: boolean; cancelled?: boolean }
  | { type: 'requestFiles' }
  | { type: 'forkFrom'; userIndex: number };

interface ExtUiRequest extends PiRecord {
  id: string;
  method: string;
  timeout?: number;
}

export class PiChat implements vscode.WebviewViewProvider, vscode.Disposable {
  private view?: vscode.WebviewView;
  private pi?: PiProcess;
  private starting?: Promise<PiProcess>;
  private readonly outbox: unknown[] = [];
  private busy = false;
  private busySince = 0;
  private readonly statuses = new Map<string, string>();
  private readonly widgets = new Map<string, { lines: string[]; placement: string }>();
  private fileCache?: { at: number; files: string[] };
  private readonly busyItem: vscode.StatusBarItem;

  constructor(
    private readonly ctx: vscode.ExtensionContext,
    private readonly out: vscode.OutputChannel,
    readonly snapshots: Snapshots,
  ) {
    this.busyItem = vscode.window.createStatusBarItem('rt4vsc.pi.busy', vscode.StatusBarAlignment.Left, 49);
    this.busyItem.name = 'Pi';
    this.busyItem.command = 'rt4vsc.pi.focus';
    ctx.subscriptions.push(
      this.busyItem,
      // The chat may be open already, saying it's off in Restricted Mode.
      vscode.workspace.onDidGrantWorkspaceTrust(() => {
        if (this.view) this.ensure().catch((e) => this.post({ t: 'error', message: errMsg(e) }));
      }),
    );
  }

  // ---- Webview ---------------------------------------------------------------------------------------
  resolveWebviewView(view: vscode.WebviewView): void {
    this.view = view;
    const ext = this.ctx.extensionUri;
    view.webview.options = {
      enableScripts: true,
      localResourceRoots: [vscode.Uri.joinPath(ext, 'media', 'pi'), vscode.Uri.joinPath(ext, 'media', 'shared'), vscode.Uri.joinPath(ext, 'dist', 'pi')],
    };
    view.webview.html = this.html(view.webview);
    view.webview.onDidReceiveMessage((m: FromWebview) => {
      this.onMessage(m).catch((e) => this.post({ t: 'error', message: errMsg(e) }));
    });
    view.onDidChangeVisibility(() => this.updateBusyItem());
    view.onDidDispose(() => (this.view = undefined));
  }

  private post(msg: unknown): void {
    if (this.view) void this.view.webview.postMessage(msg);
    else this.outbox.push(msg);
  }

  reveal(): void {
    void vscode.commands.executeCommand(`${VIEW_ID}.focus`);
  }

  // ---- Pi process ----------------------------------------------------------------------------------
  private cfg() {
    return vscode.workspace.getConfiguration('rt4vsc.pi');
  }

  cwd(): string {
    const set = this.cfg().get<string>('cwd', '').trim();
    return set || vscode.workspace.workspaceFolders?.[0]?.uri.fsPath || process.env.HOME || process.cwd();
  }

  private async ensure(resume = this.cfg().get<boolean>('resumeLastSession', true)): Promise<PiProcess> {
    if (this.pi?.running) return this.pi;
    this.requireTrust();
    if (this.starting) return this.starting;
    this.starting = this.start(resume).finally(() => (this.starting = undefined));
    return this.starting;
  }

  /** Pi loads extensions, skills and instructions from the folder it runs in, so starting it runs
   * the folder's code: never before the user has trusted the workspace. */
  private requireTrust(): void {
    if (vscode.workspace.isTrusted) return;
    const detail = 'Pi is off in Restricted Mode, because it runs code from the open folder. Trust this workspace to use it.';
    this.post({ t: 'status', state: 'stopped', detail });
    throw new Error(detail);
  }

  private async start(resume: boolean, sessionFile?: string): Promise<PiProcess> {
    this.requireTrust();
    const cfg = this.cfg();
    const args = ['--mode', 'rpc', ...cfg.get<string[]>('args', [])];
    if (sessionFile) args.push('--session', sessionFile);
    else if (resume) args.push('--continue');
    const pi = new PiProcess({
      command: cfg.get<string>('command', 'pi') || 'pi',
      args,
      cwd: this.cwd(),
      env: cfg.get<Record<string, string>>('env', {}),
      log: (l) => this.out.appendLine(l),
    });
    this.pi = pi;
    this.post({ t: 'status', state: 'starting' });
    pi.on('event', (e: PiRecord) => this.onEvent(e));
    pi.on('exit', (code: number | null, _signal: unknown, err?: Error) => {
      if (this.pi !== pi) return;
      this.setBusy(false);
      const detail = err
        ? `${err.message}. Is Pi installed? Set "rt4vsc.pi.command" to its path if it isn't on PATH.`
        : `Pi stopped${code ? ` (exit code ${code})` : ''}. Send a message to start it again.`;
      this.post({ t: 'status', state: 'stopped', detail });
    });
    pi.start();
    try {
      await this.refreshAll(pi, true);
    } catch (e) {
      this.post({ t: 'status', state: 'stopped', detail: errMsg(e) });
      throw e;
    }
    this.post({ t: 'status', state: 'ready' });
    return pi;
  }

  /** Pulls everything the view shows from Pi: state, models, levels, commands, stats, history. */
  private async refreshAll(pi: PiProcess, history: boolean): Promise<void> {
    const [state, models, commands] = await Promise.all([
      pi.request<Record<string, unknown>>('get_state'),
      pi.request<{ models: unknown[] }>('get_available_models').catch(() => ({ models: [] })),
      pi.request<{ commands: unknown[] }>('get_commands').catch(() => ({ commands: [] })),
    ]);
    this.setBusy(!!state.isStreaming);
    this.post({ t: 'state', state, models: models.models });
    this.post({ t: 'commands', commands: commands.commands });
    await this.refreshLevels(pi);
    await this.refreshStats(pi);
    if (history) {
      const { messages } = await pi.request<{ messages: unknown[] }>('get_messages');
      this.snapshots.clear();
      this.post({ t: 'history', messages, cwd: this.cwd() });
    }
    this.updateTitle(state);
  }

  private async refreshLevels(pi: PiProcess): Promise<void> {
    const r = await pi.request<{ levels: string[] }>('get_available_thinking_levels').catch(() => ({ levels: ['off'] }));
    this.post({ t: 'levels', levels: r.levels });
  }

  private async refreshStats(pi = this.pi): Promise<void> {
    if (!pi?.running) return;
    const stats = await pi.request('get_session_stats').catch(() => undefined);
    if (stats) this.post({ t: 'stats', stats });
  }

  private async refreshState(pi = this.pi): Promise<void> {
    if (!pi?.running) return;
    const state = await pi.request<Record<string, unknown>>('get_state').catch(() => undefined);
    if (state) {
      this.post({ t: 'state', state });
      this.updateTitle(state);
    }
  }

  private updateTitle(state: Record<string, unknown>): void {
    if (!this.view) return;
    const name = typeof state.sessionName === 'string' ? state.sessionName : '';
    this.view.description = name || undefined;
  }

  private onEvent(e: PiRecord): void {
    switch (e.type) {
      case 'agent_start':
        this.setBusy(true);
        break;
      case 'agent_settled':
        this.setBusy(false);
        void this.refreshStats();
        break;
      case 'tool_execution_start': {
        const args = (e.args ?? {}) as { path?: unknown };
        const callId = String(e.toolCallId ?? '');
        if (MUTATING_TOOLS.has(String(e.toolName)) && typeof args.path === 'string' && callId) {
          const file = path.resolve(this.cwd(), args.path);
          void this.snapshots.capture(callId, file).then(() => this.post({ t: 'snapshot', callId, path: file }));
        }
        break;
      }
      case 'compaction_end':
      case 'session_info_changed':
      case 'thinking_level_changed':
        void this.refreshStats();
        void this.refreshState();
        break;
      case 'extension_ui_request':
        this.onExtensionUi(e as ExtUiRequest);
        return;
      case 'extension_error':
        this.out.appendLine(`extension error in ${e.extensionPath} (${e.event}): ${e.error}`);
        return;
    }
    this.post({ t: 'event', e });
  }

  /** Extension UI: dialogs go to the view; notifications, statuses and widgets are shown natively. */
  private onExtensionUi(req: ExtUiRequest): void {
    switch (req.method) {
      case 'select':
      case 'confirm':
      case 'input':
      case 'editor':
        this.post({ t: 'ui', req: { ...req, title: stripAnsi(String(req.title ?? '')), message: stripAnsi(String(req.message ?? '')) } });
        if (!this.view?.visible) this.reveal();
        if (typeof req.timeout === 'number') setTimeout(() => this.post({ t: 'uiDone', id: req.id }), req.timeout);
        return;
      case 'notify': {
        const text = stripAnsi(String(req.message ?? ''));
        const kind = req.notifyType === 'error' ? 'showErrorMessage' : req.notifyType === 'warning' ? 'showWarningMessage' : 'showInformationMessage';
        if (kind === 'showInformationMessage' && !this.cfg().get<boolean>('showExtensionNotifications', false)) {
          this.out.appendLine(`[notify] ${text}`);
          this.post({ t: 'toast', text });
          return;
        }
        void vscode.window[kind](`Pi: ${text}`);
        return;
      }
      case 'setStatus': {
        const key = String(req.statusKey ?? '');
        const text = typeof req.statusText === 'string' ? stripAnsi(req.statusText).trim() : '';
        if ((this.statuses.get(key) ?? '') === text) return; // extensions repeat themselves a lot
        if (text) this.statuses.set(key, text);
        else this.statuses.delete(key);
        this.post({ t: 'extStatus', items: [...this.statuses.entries()].map(([k, v]) => ({ key: k, text: v })) });
        return;
      }
      case 'setWidget': {
        const key = String(req.widgetKey ?? '');
        const lines = Array.isArray(req.widgetLines) ? (req.widgetLines as unknown[]).map((l) => stripAnsi(String(l))) : undefined;
        const visible = !!lines && lines.some((l) => l.trim());
        if (!visible && !this.widgets.has(key)) return;
        if (visible && JSON.stringify(this.widgets.get(key)?.lines) === JSON.stringify(lines)) return;
        if (visible) this.widgets.set(key, { lines: lines!, placement: String(req.widgetPlacement ?? 'aboveEditor') });
        else this.widgets.delete(key);
        this.post({ t: 'widgets', widgets: [...this.widgets.entries()].map(([k, v]) => ({ key: k, ...v })) });
        return;
      }
      case 'setTitle':
        if (this.view) this.view.description = stripAnsi(String(req.title ?? '')) || undefined;
        return;
      case 'set_editor_text':
        this.post({ t: 'editorText', text: String(req.text ?? '') });
        return;
    }
  }

  private setBusy(busy: boolean): void {
    const was = this.busy;
    this.busy = busy;
    if (busy && !was) this.busySince = Date.now();
    void vscode.commands.executeCommand('setContext', 'rt4vsc.pi.busy', busy);
    this.post({ t: 'busy', busy });
    this.updateBusyItem();
    if (was && !busy) this.notifyFinished();
  }

  private updateBusyItem(): void {
    if (this.busy && !this.view?.visible) {
      this.busyItem.text = '$(loading~spin) Pi';
      this.busyItem.tooltip = 'Pi is working — click to show the chat';
      this.busyItem.show();
    } else {
      this.busyItem.hide();
    }
  }

  private notifyFinished(): void {
    if (!this.cfg().get<boolean>('notifyWhenDone', true)) return;
    if (Date.now() - this.busySince < 15_000) return;
    if (vscode.window.state.focused && this.view?.visible) return;
    void vscode.window.showInformationMessage('Pi has finished.', 'Show').then((a) => a && this.reveal());
  }

  // ---- Messages from the webview ---------------------------------------------------------------
  private async onMessage(m: FromWebview): Promise<void> {
    switch (m.type) {
      case 'ready':
        for (const msg of this.outbox.splice(0)) this.post(msg);
        this.post({ t: 'busy', busy: this.busy });
        this.post({ t: 'extStatus', items: [...this.statuses.entries()].map(([k, v]) => ({ key: k, text: v })) });
        if (this.pi?.running) await this.refreshAll(this.pi, true);
        else if (vscode.workspace.isTrusted) await this.ensure();
        else await this.ensure().catch(() => undefined); // the view says why
        return;
      case 'send':
        return this.send(m.text, m.images, m.mode);
      case 'abort':
        await this.pi?.request('abort').catch(() => undefined);
        return;
      case 'clearQueue': {
        const r = await this.pi?.request<{ steering: string[]; followUp: string[] }>('clear_queue').catch(() => undefined);
        if (r) this.post({ t: 'editorText', text: [...r.steering, ...r.followUp].join('\n\n'), append: true });
        return;
      }
      case 'setModel': {
        const pi = await this.ensure();
        await pi.request('set_model', { provider: m.provider, modelId: m.modelId });
        await this.refreshState(pi);
        await this.refreshLevels(pi);
        await this.refreshStats(pi);
        return;
      }
      case 'setThinking': {
        const pi = await this.ensure();
        await pi.request('set_thinking_level', { level: m.level });
        await this.refreshState(pi);
        return;
      }
      case 'command':
        return this.runCommand(m.name, m.arg);
      case 'openFile':
        return this.openFile(m.path, m.line);
      case 'openLink':
        if (/^https?:|^mailto:/i.test(m.href)) await openLink(m.href);
        else {
          const [p, frag] = m.href.split('#');
          const line = /^L?(\d+)/.exec(frag ?? '')?.[1];
          await this.openFile(decodeURIComponent(p), line ? Number(line) : undefined);
        }
        return;
      case 'diff':
        return this.snapshots.showDiff(m.callId, m.path);
      case 'revert':
        if (await this.snapshots.revert(m.callId, m.path)) this.post({ t: 'reverted', callId: m.callId, path: m.path });
        return;
      case 'uiResponse': {
        const { type: _t, ...rest } = m;
        this.pi?.send({ type: 'extension_ui_response', ...rest });
        return;
      }
      case 'requestFiles':
        this.post({ t: 'files', files: await this.workspaceFiles() });
        return;
      case 'forkFrom':
        return this.fork(m.userIndex);
    }
  }

  async send(text: string, images?: { data: string; mimeType: string }[], mode?: 'steer' | 'followUp'): Promise<void> {
    const pi = await this.ensure();
    const imgs = images?.length ? images.map((i) => ({ type: 'image', data: i.data, mimeType: i.mimeType })) : undefined;
    if (this.busy) {
      // Mid-run: queue it. Steering lands after the current tool calls; a follow-up after the run.
      await pi.request(mode === 'followUp' ? 'follow_up' : 'steer', { message: text, images: imgs });
      return;
    }
    this.snapshots.newRun();
    const r = await pi.request<{ disposition?: string }>('prompt', { message: text, images: imgs });
    if (r?.disposition === 'handled') {
      // An extension command ran without a model turn; its output may have changed state.
      await this.refreshState(pi);
      await this.refreshStats(pi);
    }
  }

  /** Client-side slash commands and view-title actions. */
  async runCommand(name: string, arg?: string): Promise<void> {
    switch (name) {
      case 'new': {
        const pi = await this.ensure(false);
        const r = await pi.request<{ cancelled?: boolean }>('new_session');
        if (r?.cancelled) return;
        this.statuses.clear();
        await this.refreshAll(pi, true);
        return;
      }
      case 'sessions':
        return this.pickSession();
      case 'compact': {
        const pi = await this.ensure();
        this.post({ t: 'notice', text: 'Compacting the conversation…' });
        await pi.request('compact', arg ? { customInstructions: arg } : {});
        await this.refreshAll(pi, true);
        return;
      }
      case 'name': {
        const pi = await this.ensure();
        const name = arg ?? (await vscode.window.showInputBox({ prompt: 'Name this Pi session', value: (this.view?.description as string) ?? '' }));
        if (name === undefined) return;
        await pi.request('set_session_name', { name });
        await this.refreshState(pi);
        return;
      }
      case 'export': {
        const pi = await this.ensure();
        const r = await pi.request<{ path: string }>('export_html', arg ? { outputPath: arg } : {});
        const open = await vscode.window.showInformationMessage(`Exported the session to ${r.path}`, 'Open');
        if (open) await vscode.env.openExternal(vscode.Uri.file(r.path));
        return;
      }
      case 'restart':
        this.pi?.dispose();
        this.pi = undefined;
        await this.ensure(true);
        return;
      case 'changes':
        return this.reviewChanges();
      case 'copyLast': {
        const pi = await this.ensure();
        const r = await pi.request<{ text: string | null }>('get_last_assistant_text');
        if (r.text) await vscode.env.clipboard.writeText(r.text);
        return;
      }
      default:
        this.post({ t: 'error', message: `Unknown command /${name}` });
    }
  }

  async pickSession(): Promise<void> {
    const cwd = this.cwd();
    const sessions = listSessions(cwd);
    if (!sessions.length) {
      void vscode.window.showInformationMessage(`No saved Pi sessions for ${cwd} yet.`);
      return;
    }
    const pick = await vscode.window.showQuickPick(
      sessions.map((s) => ({
        label: s.name ?? s.firstPrompt ?? s.id,
        description: s.name && s.firstPrompt ? s.firstPrompt : undefined,
        detail: `${s.userMessages} prompt${s.userMessages === 1 ? '' : 's'}, ${relTime(s.modified)}`,
        s,
      })),
      { placeHolder: 'Resume a Pi session', matchOnDescription: true, matchOnDetail: false },
    );
    if (!pick) return;
    const pi = await this.ensure();
    const r = await pi.request<{ cancelled?: boolean }>('switch_session', { sessionPath: pick.s.file });
    if (r?.cancelled) return;
    await this.refreshAll(pi, true);
  }

  private async fork(userIndex: number): Promise<void> {
    const pi = await this.ensure();
    const { messages } = await pi.request<{ messages: { entryId: string; text: string }[] }>('get_fork_messages');
    const target = messages[userIndex];
    if (!target) throw new Error('That message can’t be forked from.');
    const r = await pi.request<{ text?: string; cancelled?: boolean }>('fork', { entryId: target.entryId });
    if (r.cancelled) return;
    await this.refreshAll(pi, true);
    this.post({ t: 'editorText', text: r.text ?? target.text });
  }

  /** Files changed since the last prompt: pick one to see its diff (or revert it). */
  private async reviewChanges(): Promise<void> {
    const changes = this.snapshots.runChanges();
    if (!changes.length) {
      void vscode.window.showInformationMessage('Pi hasn’t changed any files since your last message.');
      return;
    }
    const cwd = this.cwd();
    const revert: vscode.QuickInputButton = { iconPath: new vscode.ThemeIcon('discard'), tooltip: 'Revert this file' };
    const qp = vscode.window.createQuickPick<vscode.QuickPickItem & { file: string }>();
    qp.items = changes.map((c) => ({
      label: path.relative(cwd, c.file) || c.file,
      description: c.before === null ? 'new file' : undefined,
      file: c.file,
      buttons: [revert],
    }));
    qp.placeholder = 'Files Pi changed in the last run — pick one to see the diff';
    qp.onDidAccept(() => {
      const it = qp.selectedItems[0];
      if (it) void this.snapshots.showDiff(undefined, it.file);
    });
    qp.onDidTriggerItemButton((e) => void this.snapshots.revert(undefined, e.item.file));
    qp.onDidHide(() => qp.dispose());
    qp.show();
  }

  async openFile(file: string, line?: number): Promise<void> {
    if (!file) return;
    const full = path.isAbsolute(file) ? file : path.join(this.cwd(), file);
    try {
      const uri = vscode.Uri.file(full);
      const stat = await vscode.workspace.fs.stat(uri);
      if (stat.type & vscode.FileType.Directory) {
        await vscode.commands.executeCommand('revealInExplorer', uri);
        return;
      }
      const opts: vscode.TextDocumentShowOptions = { preview: true };
      if (line && line > 0) {
        const pos = new vscode.Position(line - 1, 0);
        opts.selection = new vscode.Range(pos, pos);
      }
      await vscode.commands.executeCommand('vscode.open', uri, opts);
    } catch {
      void vscode.window.showWarningMessage(`Pi: can't open ${full}`);
    }
  }

  private async workspaceFiles(): Promise<string[]> {
    if (this.fileCache && Date.now() - this.fileCache.at < 30_000) return this.fileCache.files;
    const uris = await vscode.workspace.findFiles('**/*', '{**/node_modules/**,**/.git/**,**/dist/**,**/out/**,**/.venv/**,**/__pycache__/**}', 8000);
    const cwd = this.cwd();
    const files = uris.map((u) => path.relative(cwd, u.fsPath)).filter((p) => !p.startsWith('..')).sort();
    this.fileCache = { at: Date.now(), files };
    return files;
  }

  /** Puts text (a code reference, a file mention) into the composer and shows the chat. */
  addContext(text: string): void {
    this.reveal();
    this.post({ t: 'editorText', text, append: true });
  }

  /** For tests and the log: whether Pi is up, busy, and which session it's on. */
  async debugInfo(): Promise<{ running: boolean; busy: boolean; sessionId?: string; model?: string }> {
    const running = !!this.pi?.running;
    if (!running) return { running, busy: this.busy };
    const st = await this.pi!.request<Record<string, any>>('get_state').catch(() => undefined);
    return { running, busy: this.busy, sessionId: st?.sessionId, model: st?.model ? `${st.model.provider}/${st.model.id}` : undefined };
  }

  stop(): Promise<unknown> | undefined {
    return this.pi?.request('abort').catch(() => undefined);
  }

  showLog(): void {
    this.out.show(true);
  }

  dispose(): void {
    this.pi?.dispose();
  }

  private html(w: vscode.Webview): string {
    const uri = (...p: string[]) => w.asWebviewUri(vscode.Uri.joinPath(this.ctx.extensionUri, ...p)).toString();
    const nonce = cspNonce();
    const csp = [
      "default-src 'none'",
      ...CSP_LOCKDOWN,
      `img-src ${w.cspSource} https: data: blob:`,
      `style-src ${w.cspSource} 'unsafe-inline'`,
      `font-src ${w.cspSource}`,
      `script-src 'nonce-${nonce}'`,
    ].join('; ');
    return `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="${csp}">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<link rel="stylesheet" href="${uri('dist', 'pi', 'codicon.css')}">
<link rel="stylesheet" href="${uri('media', 'shared', 'theme.css')}">
<link rel="stylesheet" href="${uri('media', 'pi', 'chat.css')}">
</head>
<body>
<div id="app"></div>
<script nonce="${nonce}" src="${uri('dist', 'pi', 'chat.js')}"></script>
</body>
</html>`;
  }
}

export function errMsg(e: unknown): string {
  return e instanceof Error ? e.message : String(e);
}

export function relTime(d: Date, now = new Date()): string {
  const s = (now.getTime() - d.getTime()) / 1000;
  if (s < 60) return 'just now';
  if (s < 3600) return `${Math.floor(s / 60)} min ago`;
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`;
  if (s < 7 * 86400) return `${Math.floor(s / 86400)} d ago`;
  return d.toLocaleDateString();
}
