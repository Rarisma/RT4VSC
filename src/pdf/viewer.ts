// The PDF viewer: a read-only custom editor whose webview (webview/pdf/viewer.ts) renders the
// file with pdf.js. The host reads the bytes with workspace.fs and posts them to the webview, so
// it works for any file system, including the remote one under Remote-SSH (the extension host
// runs remotely, the webview locally).
import * as path from 'path';
import * as vscode from 'vscode';
import { openLink } from '../browser';
import { CSP_LOCKDOWN, cspNonce } from '../webview';
import type { Reading } from './readtime';

export const VIEW_TYPE = 'rt4vsc.pdf.viewer';

/** Where the reader was in a file (mirrors Saved in webview/pdf/viewer.ts). */
interface Saved {
  page: number;
  within: number;
  x: number;
  mode: string;
  scale: number;
  rotation: number;
}

/** What the webview last reported (also returned by the hidden rt4vsc.pdf.state command). */
export interface ViewerState {
  page: number;
  pages: number;
  scale: number;
  mode: string;
  rotation: number;
  contentBox: { left: number; right: number; top: number; bottom: number } | null;
  find: { query: string; total: number; current: number };
  saved: Saved;
}

type FromWebview =
  | ({ type: 'state' } & ViewerState)
  | { type: 'ready' }
  | { type: 'error'; message: string }
  | { type: 'phase'; phase: string }
  | { type: 'openExternal'; url: string }
  | { type: 'needPassword'; retry: boolean }
  | ({ type: 'words' } & Reading);

export interface Viewer {
  uri: vscode.Uri;
  panel: vscode.WebviewPanel;
  state?: ViewerState;
  /** Words per page, once the webview has counted them (for the read-time estimate). */
  reading?: Reading;
  error?: string;
  /** Load progress, for diagnosing a viewer that stays blank: shell → ready → sent → (state). */
  phase: string;
  post(msg: unknown): void;
}

const POSITIONS_KEY = 'rt4vsc.pdf.positions';
const MAX_POSITIONS = 300;

export class PdfViewerProvider implements vscode.CustomReadonlyEditorProvider {
  readonly viewers = new Set<Viewer>();
  private readonly changed = new vscode.EventEmitter<void>();
  /** Fires when a viewer's page, word counts or focus change (for the status bar). */
  readonly onDidChange = this.changed.event;

  constructor(private readonly context: vscode.ExtensionContext) {}

  openCustomDocument(uri: vscode.Uri): vscode.CustomDocument {
    return { uri, dispose: () => {} };
  }

  /**
   * The viewer a command should act on: the active one; else the one showing `uri` (title bar
   * buttons pass it); else the one in the active tab group's active tab; else the only visible one.
   */
  target(uri?: vscode.Uri): Viewer | undefined {
    const all = [...this.viewers];
    const showing = (u: vscode.Uri) => all.find((v) => v.panel.visible && v.uri.toString() === u.toString());
    const tab = vscode.window.tabGroups.activeTabGroup.activeTab?.input;
    const visible = all.filter((v) => v.panel.visible);
    return (
      all.find((v) => v.panel.active) ??
      (uri && showing(uri)) ??
      (tab instanceof vscode.TabInputCustom && tab.viewType === VIEW_TYPE ? showing(tab.uri) : undefined) ??
      (visible.length === 1 ? visible[0] : undefined)
    );
  }

  resolveCustomEditor(document: vscode.CustomDocument, panel: vscode.WebviewPanel): void {
    const uri = document.uri;
    const webview = panel.webview;
    const ext = this.context.extensionUri;
    webview.options = {
      enableScripts: true,
      localResourceRoots: [
        vscode.Uri.joinPath(ext, 'media', 'pdf'),
        vscode.Uri.joinPath(ext, 'media', 'shared'),
        vscode.Uri.joinPath(ext, 'dist', 'pdf'),
      ],
    };
    const viewer: Viewer = { uri, panel, phase: 'shell', post: (msg) => void webview.postMessage(msg) };
    this.viewers.add(viewer);
    webview.html = this.shell(webview);

    const send = async (reload: boolean) => {
      try {
        // A fresh copy: readFile may hand back a view into a larger pooled buffer.
        const data = new Uint8Array(await vscode.workspace.fs.readFile(uri));
        viewer.post({ type: 'load', data, reload, restore: reload ? undefined : this.position(uri) });
        viewer.phase = `sent ${data.byteLength} bytes`;
      } catch (e) {
        const msg = e instanceof Error ? e.message : String(e);
        vscode.window.showErrorMessage(`Couldn't read ${path.basename(uri.path)}: ${msg}`);
      }
    };

    // Reload when the file changes on disk (e.g. LaTeX rebuilt it), keeping the place.
    let reloadTimer: ReturnType<typeof setTimeout> | undefined;
    const watcher = vscode.workspace.createFileSystemWatcher(
      new vscode.RelativePattern(vscode.Uri.joinPath(uri, '..'), path.posix.basename(uri.path)),
    );
    const onChange = () => {
      clearTimeout(reloadTimer);
      reloadTimer = setTimeout(() => void send(true), 400);
    };

    const subs: vscode.Disposable[] = [
      watcher,
      watcher.onDidChange(onChange),
      watcher.onDidCreate(onChange),
      panel.onDidChangeViewState(() => this.changed.fire()),
      webview.onDidReceiveMessage(async (m: FromWebview) => {
        switch (m.type) {
          case 'ready':
            viewer.phase = 'ready';
            return send(false);
          case 'state': {
            const { type: _, ...state } = m;
            viewer.state = state;
            this.changed.fire();
            return this.remember(uri, state.saved);
          }
          case 'words':
            viewer.reading = { words: m.words, refsPage: m.refsPage };
            this.changed.fire();
            return;
          case 'error':
            viewer.error = m.message;
            return;
          case 'phase':
            viewer.phase = m.phase;
            return;
          case 'openExternal':
            if (/^(https?|mailto):/i.test(m.url)) await openLink(m.url);
            return;
          case 'needPassword': {
            const password = await vscode.window.showInputBox({
              title: path.basename(uri.path),
              prompt: m.retry ? 'Wrong password, try again' : 'This PDF is password protected',
              password: true,
              ignoreFocusOut: true,
            });
            viewer.post({ type: 'password', password });
            return;
          }
        }
      }),
    ];
    panel.onDidDispose(() => {
      clearTimeout(reloadTimer);
      this.viewers.delete(viewer);
      subs.forEach((s) => s.dispose());
      this.changed.fire();
    });
  }

  private position(uri: vscode.Uri): Saved | undefined {
    return this.context.globalState.get<Record<string, Saved>>(POSITIONS_KEY, {})[uri.toString()];
  }

  private rememberTimer: ReturnType<typeof setTimeout> | undefined;
  private pending = new Map<string, Saved>();
  /** Saves the reading position per file (debounced; oldest entries dropped past a limit). */
  private remember(uri: vscode.Uri, saved: Saved | undefined): void {
    if (!saved) return;
    this.pending.set(uri.toString(), saved);
    clearTimeout(this.rememberTimer);
    this.rememberTimer = setTimeout(() => {
      const all = { ...this.context.globalState.get<Record<string, Saved>>(POSITIONS_KEY, {}) };
      for (const [k, v] of this.pending) {
        delete all[k]; // re-insert so key order is least- to most-recently used
        all[k] = v;
      }
      this.pending.clear();
      const keys = Object.keys(all);
      for (const k of keys.slice(0, Math.max(0, keys.length - MAX_POSITIONS))) delete all[k];
      void this.context.globalState.update(POSITIONS_KEY, all);
    }, 1000);
  }

  private shell(webview: vscode.Webview): string {
    const ext = this.context.extensionUri;
    const uri = (...p: string[]) => webview.asWebviewUri(vscode.Uri.joinPath(ext, ...p)).toString();
    const dir = (...p: string[]) => uri(...p) + '/';
    const nonce = cspNonce();
    const csp = [
      "default-src 'none'",
      ...CSP_LOCKDOWN,
      `img-src ${webview.cspSource} data: blob:`,
      `style-src ${webview.cspSource} 'unsafe-inline'`,
      `font-src ${webview.cspSource} data: blob:`,
      // pdf.js compiles its image decoders (JPEG 2000, JBIG2) and colour management to wasm.
      `script-src 'nonce-${nonce}' 'wasm-unsafe-eval'`,
      // The worker is fetched and started from a blob: URL (see startWorker in the webview).
      'worker-src blob:',
      `connect-src ${webview.cspSource} data: blob:`,
    ].join('; ');
    return `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="${csp}">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<link rel="stylesheet" href="${uri('dist', 'pdf', 'codicon.css')}">
<link rel="stylesheet" href="${uri('media', 'pdf', 'viewer.css')}">
</head>
<body data-worker="${uri('dist', 'pdf', 'pdf.worker.min.mjs')}" data-cmaps="${dir('dist', 'pdf', 'cmaps')}" data-fonts="${dir('dist', 'pdf', 'standard_fonts')}" data-wasm="${dir('dist', 'pdf', 'wasm')}">
<div id="viewer" tabindex="0"><div id="pages"></div></div>
<div id="message" hidden></div>
<div id="findbar" hidden>
  <input id="find-input" type="text" placeholder="Find" aria-label="Find" spellcheck="false">
  <span id="find-count"></span>
  <button id="find-prev" class="codicon codicon-arrow-up" title="Previous Match (⇧Enter)" aria-label="Previous match"></button>
  <button id="find-next" class="codicon codicon-arrow-down" title="Next Match (Enter)" aria-label="Next match"></button>
  <button id="find-close" class="codicon codicon-close" title="Close (Escape)" aria-label="Close find"></button>
</div>
<script nonce="${nonce}" src="${uri('dist', 'pdf', 'viewer.js')}"></script>
</body>
</html>`;
  }
}
