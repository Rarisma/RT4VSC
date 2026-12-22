// Pi tweak: the Pi coding agent's chat in VS Code's secondary sidebar, driven over Pi's own RPC mode.
// (Successor to the standalone pi-sidebar extension, which went through the pi-acp adapter.)
import * as path from 'path';
import * as vscode from 'vscode';
import { PiChat, VIEW_ID } from './chat';
import { BEFORE_SCHEME, Snapshots } from './snapshots';

export function activate(context: vscode.ExtensionContext): void {
  const out = vscode.window.createOutputChannel('Pi');
  const snapshots = new Snapshots();
  const chat = new PiChat(context, out, snapshots);

  context.subscriptions.push(
    out,
    chat,
    vscode.workspace.registerTextDocumentContentProvider(BEFORE_SCHEME, snapshots),
    vscode.window.registerWebviewViewProvider(VIEW_ID, chat, { webviewOptions: { retainContextWhenHidden: true } }),
    vscode.commands.registerCommand('rt4vsc.pi.focus', () => chat.reveal()),
    vscode.commands.registerCommand('rt4vsc.pi.newChat', () => chat.runCommand('new')),
    vscode.commands.registerCommand('rt4vsc.pi.sessions', () => chat.pickSession()),
    vscode.commands.registerCommand('rt4vsc.pi.stop', () => chat.stop()),
    vscode.commands.registerCommand('rt4vsc.pi.compact', () => chat.runCommand('compact')),
    vscode.commands.registerCommand('rt4vsc.pi.rename', () => chat.runCommand('name')),
    vscode.commands.registerCommand('rt4vsc.pi.export', () => chat.runCommand('export')),
    vscode.commands.registerCommand('rt4vsc.pi.changes', () => chat.runCommand('changes')),
    vscode.commands.registerCommand('rt4vsc.pi.copyLast', () => chat.runCommand('copyLast')),
    vscode.commands.registerCommand('rt4vsc.pi.restart', () => chat.runCommand('restart')),
    vscode.commands.registerCommand('rt4vsc.pi.showLog', () => chat.showLog()),
    vscode.commands.registerCommand('rt4vsc.pi.debugInfo', () => chat.debugInfo()),

    // Editor → chat: the selection (or the current line) as a fenced snippet with its location.
    vscode.commands.registerCommand('rt4vsc.pi.addSelection', () => {
      const ed = vscode.window.activeTextEditor;
      if (!ed) return;
      const rel = relPath(chat.cwd(), ed.document.uri);
      const parts = ed.selections.map((sel) => {
        const range = sel.isEmpty ? ed.document.lineAt(sel.active.line).range : sel;
        const a = range.start.line + 1;
        const b = range.end.character === 0 && range.end.line > range.start.line ? range.end.line : range.end.line + 1;
        const text = ed.document.getText(new vscode.Range(range.start.line, 0, b - 1, ed.document.lineAt(b - 1).text.length));
        const fence = text.includes('```') ? '````' : '```';
        return `\`${rel}:${a === b ? a : `${a}-${b}`}\`\n${fence}${ed.document.languageId}\n${text}\n${fence}`;
      });
      chat.addContext(parts.join('\n\n') + '\n\n');
    }),
    // Explorer/editor title → chat: mention the file(s) by path; Pi reads them itself.
    vscode.commands.registerCommand('rt4vsc.pi.addFile', (uri?: vscode.Uri, all?: vscode.Uri[]) => {
      const uris = all?.length ? all : uri ? [uri] : vscode.window.activeTextEditor ? [vscode.window.activeTextEditor.document.uri] : [];
      if (!uris.length) return;
      chat.addContext(uris.map((u) => `@${relPath(chat.cwd(), u)}`).join(' ') + ' ');
    }),
  );
}

function relPath(cwd: string, uri: vscode.Uri): string {
  const rel = path.relative(cwd, uri.fsPath);
  return rel && !rel.startsWith('..') && !path.isAbsolute(rel) ? rel : uri.fsPath;
}
