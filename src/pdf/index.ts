// PDF tweak: RT4VSC's own PDF viewer (pdf.js in a custom editor), with its controls in the editor
// title bar and a default zoom that fits the text block, not the paper, to the pane width.
// Zotero papers open in it; any other PDF can be opened with "Open in PDF Viewer" or
// "Reopen Editor With…".
import * as vscode from 'vscode';
import { readingStatus } from './readtime';
import { PdfViewerProvider, VIEW_TYPE } from './viewer';

export { VIEW_TYPE } from './viewer';

/** Title bar / keybinding commands that are passed straight to the webview. */
const WEBVIEW_COMMANDS = [
  'zoomIn',
  'zoomOut',
  'zoomReset',
  'fitContent',
  'fitWidth',
  'fitPage',
  'prevPage',
  'nextPage',
  'firstPage',
  'lastPage',
  'find',
  'findNext',
  'findPrev',
  'rotateCw',
  'rotateCcw',
] as const;

export function activate(context: vscode.ExtensionContext): void {
  const provider = new PdfViewerProvider(context);
  const register = (id: string, fn: (...args: any[]) => unknown) =>
    context.subscriptions.push(vscode.commands.registerCommand(id, fn));

  context.subscriptions.push(
    vscode.window.registerCustomEditorProvider(VIEW_TYPE, provider, {
      webviewOptions: { retainContextWhenHidden: true },
      supportsMultipleEditorsPerDocument: true,
    }),
  );

  for (const name of WEBVIEW_COMMANDS) {
    // Title bar buttons pass the editor's resource URI.
    register(`rt4vsc.pdf.${name}`, (uri?: vscode.Uri) => {
      provider.target(uri instanceof vscode.Uri ? uri : undefined)?.post({ type: 'command', command: name });
    });
  }

  register('rt4vsc.pdf.goToPage', async (uri?: vscode.Uri) => {
    const v = provider.target(uri instanceof vscode.Uri ? uri : undefined);
    if (!v) return;
    const pages = v.state?.pages ?? 0;
    const value = await vscode.window.showInputBox({
      title: 'Go to Page',
      prompt: pages ? `1–${pages}` : undefined,
      value: v.state ? String(v.state.page) : undefined,
      validateInput: (s) => (/^\s*\d+\s*$/.test(s) && (!pages || (+s >= 1 && +s <= pages)) ? undefined : `A page number${pages ? ` from 1 to ${pages}` : ''}`),
    });
    if (value) v.post({ type: 'command', command: 'goToPage', arg: Number(value) });
  });

  // Open any PDF in this viewer: from the explorer, an editor tab, or a file picker.
  register('rt4vsc.pdf.open', async (uri?: vscode.Uri) => {
    let target = uri instanceof vscode.Uri ? uri : undefined;
    if (!target) {
      const input = vscode.window.tabGroups.activeTabGroup.activeTab?.input;
      if (input instanceof vscode.TabInputCustom || input instanceof vscode.TabInputText) target = input.uri;
    }
    if (!target || !target.path.toLowerCase().endsWith('.pdf')) {
      const picked = await vscode.window.showOpenDialog({ filters: { PDF: ['pdf'] }, canSelectMany: false });
      target = picked?.[0];
    }
    if (target) await vscode.commands.executeCommand('vscode.openWith', target, VIEW_TYPE, { preview: false });
  });

  // Status bar: page counter and estimated reading time left, for the PDF in the active editor.
  const status = vscode.window.createStatusBarItem('rt4vsc.pdf.reading', vscode.StatusBarAlignment.Right, 100);
  status.name = 'PDF Page and Reading Time';
  status.command = 'rt4vsc.pdf.goToPage';
  const updateStatus = () => {
    const cfg = vscode.workspace.getConfiguration('rt4vsc.pdf');
    const v = [...provider.viewers].find((x) => x.panel.active);
    if (!v?.state || !cfg.get<boolean>('showReadingStatus', true)) return status.hide();
    const wpm = Math.max(50, cfg.get<number>('readingSpeed', 200));
    const { page, pages, saved } = v.state;
    const s = readingStatus(page, pages, { page: saved.page, within: saved.within }, v.reading, wpm, Math.round((v.state.scale * 100 * 72) / 96));
    status.text = s.text;
    status.tooltip = s.tooltip;
    status.show();
  };
  context.subscriptions.push(
    status,
    provider.onDidChange(updateStatus),
    vscode.window.tabGroups.onDidChangeTabs(updateStatus),
    vscode.workspace.onDidChangeConfiguration((e) => e.affectsConfiguration('rt4vsc.pdf') && updateStatus()),
  );

  register('rt4vsc.pdf.reopenWith', () => vscode.commands.executeCommand('workbench.action.reopenWithEditor'));

  // Not in the palette: what the active viewer last reported (page, zoom, fit mode, find). For
  // tests and debugging.
  register('rt4vsc.pdf.state', (uri?: vscode.Uri) => {
    const v = provider.target(uri instanceof vscode.Uri ? uri : undefined) ?? [...provider.viewers][0];
    return v ? { ...v.state, error: v.error, phase: v.phase, reading: v.reading, status: { text: status.text, tooltip: status.tooltip } } : undefined;
  });
}
