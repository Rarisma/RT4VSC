// Markdown (RT4VSC): notes inside a vault (a folder with .obsidian/) open in a Live Preview editor.
// Cmd/Ctrl+E switches to VS Code's plain text editor and back.
import * as vscode from 'vscode';
import { ReaderProvider, VIEW_TYPE, closeTabs } from './reader';
import { isMarkdownFile } from './vault';
import { Vaults } from './vaults';
import { ExportFormat, exportNote } from './exporter';
import { WordCountStatus } from './wordcountStatus';
import { migrateSettings, reopenOldTabs } from './migrate';
import { useFolderForNotes } from './notesFolder';
import { addon } from './addon';

export function activate(context: vscode.ExtensionContext): void {
  void migrateSettings(context, VIEW_TYPE);
  const vaults = new Vaults();
  const provider = new ReaderProvider(context, vaults);
  const wordCount = new WordCountStatus(provider);
  provider.onCountsChanged = () => wordCount.update();
  context.subscriptions.push(wordCount);
  context.subscriptions.push(
    vaults,
    vscode.window.registerCustomEditorProvider(VIEW_TYPE, provider, {
      webviewOptions: { retainContextWhenHidden: true }, // find is our own (webview/obsidian/find.ts)
      supportsMultipleEditorsPerDocument: true,
    }),
  );
  void reopenOldTabs(VIEW_TYPE);
  addon?.activate(context, provider.forAddon);

  const inVault = (uri: vscode.Uri | undefined): boolean =>
    !!uri && uri.scheme === 'file' && isMarkdownFile(uri.fsPath) && !!vaults.forFile(uri.fsPath);

  // ---- Open vault notes in the reader by default -------------------------------------------
  const converting = new Set<string>();
  /** Reader tabs that just closed, so a text tab replacing one ("Reopen Editor With…") is left alone. */
  const readerClosedAt = new Map<string, number>();
  const isReaderTab = (t: vscode.Tab, key: string) =>
    t.input instanceof vscode.TabInputCustom && t.input.viewType === VIEW_TYPE && t.input.uri.toString() === key;
  const convert = async (tab: vscode.Tab) => {
    if (!(tab.input instanceof vscode.TabInputText)) return;
    if (!vscode.workspace.getConfiguration('rt4vsc.markdown').get<boolean>('openByDefault', true)) return;
    const uri = tab.input.uri;
    const key = uri.toString();
    const column = tab.group.viewColumn;
    if (tab.isDirty || provider.sourceMode.has(key) || !inVault(uri)) return;
    const token = `${key}@${column}`;
    if (converting.has(token)) return;
    // Opened as text while the reader is (or just was) open here: the user picked the text editor.
    if (tab.group.tabs.some((t) => isReaderTab(t, key)) || Date.now() - (readerClosedAt.get(token) ?? 0) < 2000) {
      provider.sourceMode.add(key);
      return;
    }
    converting.add(token);
    try {
      // Keep the place the text editor was opened at (search results, go-to-line, ...).
      const editor = vscode.window.visibleTextEditors.find((e) => e.document.uri.toString() === key && e.viewColumn === column);
      const line = editor?.selection.active.line ?? 0;
      if (line > 0) provider.setPendingScroll(uri, { line });
      await provider.showReader(uri, column, { preview: tab.isPreview, preserveFocus: !tab.isActive });
      await closeTabs(uri, column, 'text');
    } finally {
      converting.delete(token);
    }
  };

  const forgetSourceMode = (tab: vscode.Tab) => {
    if (!(tab.input instanceof vscode.TabInputText)) return;
    const key = tab.input.uri.toString();
    const stillOpen = vscode.window.tabGroups.all.some((g) =>
      g.tabs.some((t) => t.input instanceof vscode.TabInputText && t.input.uri.toString() === key),
    );
    if (!stillOpen) provider.sourceMode.delete(key);
  };

  context.subscriptions.push(
    vscode.window.tabGroups.onDidChangeTabs((e) => {
      for (const t of e.closed) {
        if (t.input instanceof vscode.TabInputCustom && t.input.viewType === VIEW_TYPE) {
          readerClosedAt.set(`${t.input.uri.toString()}@${t.group.viewColumn}`, Date.now());
        }
      }
      e.closed.forEach(forgetSourceMode);
      [...e.opened, ...e.changed].forEach((t) => void convert(t));
    }),
  );
  // Notes already open when the extension starts (it activates on the first markdown file).
  for (const group of vscode.window.tabGroups.all) for (const tab of group.tabs) void convert(tab);

  // ---- Context key for the Cmd+E binding and the editor title button -------------------------
  const updateContext = (editor: vscode.TextEditor | undefined) =>
    void vscode.commands.executeCommand('setContext', 'rt4vsc.markdown.inVault', inVault(editor?.document.uri));
  updateContext(vscode.window.activeTextEditor);
  context.subscriptions.push(vscode.window.onDidChangeActiveTextEditor(updateContext));

  // ---- Commands --------------------------------------------------------------------------------
  const activeReaderTab = (): { uri: vscode.Uri; column: vscode.ViewColumn } | undefined => {
    const tab = vscode.window.tabGroups.activeTabGroup.activeTab;
    if (tab?.input instanceof vscode.TabInputCustom && tab.input.viewType === VIEW_TYPE) {
      return { uri: tab.input.uri, column: tab.group.viewColumn };
    }
    return undefined;
  };

  context.subscriptions.push(
    vscode.commands.registerCommand('rt4vsc.markdown.toggleMode', async () => {
      const reader = activeReaderTab();
      if (reader) return provider.toEditor(reader.uri, reader.column, provider.activeReader()?.topLine);
      const editor = vscode.window.activeTextEditor;
      if (editor && isMarkdownFile(editor.document.uri.fsPath)) await provider.toReader(editor);
    }),
    vscode.commands.registerCommand('rt4vsc.markdown.openReader', async (uri?: vscode.Uri) => {
      const target = uri ?? vscode.window.activeTextEditor?.document.uri;
      if (!target) return;
      const editor = vscode.window.activeTextEditor;
      if (editor && editor.document.uri.toString() === target.toString()) return provider.toReader(editor);
      await provider.showReader(target, vscode.ViewColumn.Active);
    }),
    // Follows a link from the active reader, as a click would (used by the integration tests).
    vscode.commands.registerCommand('rt4vsc.markdown.followLink', async (file: string, sub?: string, newTab = false) => {
      const r = provider.activeReader();
      if (r) await provider.navigate(r, vscode.Uri.file(file), sub, newTab);
    }),
    // Insert / Format items (right-click menu and command palette), carried out in the webview.
    ...[
      'table', 'task', 'bullet', 'numbered', 'quote', 'callout', 'code', 'math', 'divider', 'wikilink', 'link',
      'bold', 'italic', 'strike', 'highlight', 'inlineCode',
    ].map((kind) =>
      vscode.commands.registerCommand(`rt4vsc.markdown.insert.${kind}`, () => provider.activeReader()?.post({ type: 'insert', kind })),
    ),
    vscode.commands.registerCommand('rt4vsc.markdown.useFolderForNotes', (uri?: vscode.Uri) => useFolderForNotes(vaults, VIEW_TYPE, uri)),
    // Find and replace runs in the webview; these carry the keys when focus isn't in it.
    ...(['find', 'replace', 'findNext', 'findPrevious'] as const).map((command) =>
      vscode.commands.registerCommand(`rt4vsc.markdown.${command}`, () =>
        provider.activeReader()?.post({ type: 'find', action: command === 'findNext' ? 'next' : command === 'findPrevious' ? 'previous' : command }),
      ),
    ),
    vscode.commands.registerCommand('rt4vsc.markdown.export', (uri?: vscode.Uri) => exportNote(vaults, uri instanceof vscode.Uri ? uri : undefined)),
    ...(['docx', 'odt', 'latex', 'pdf'] as ExportFormat[]).map((f) =>
      vscode.commands.registerCommand(`rt4vsc.markdown.export.${f}`, (uri?: vscode.Uri) => exportNote(vaults, uri instanceof vscode.Uri ? uri : undefined, f)),
    ),
    vscode.commands.registerCommand('rt4vsc.markdown.fixAllSpelling', () => provider.requestFixAllSpelling()),
    vscode.commands.registerCommand('rt4vsc.markdown.removeDoubleSpaces', () => provider.activeReader()?.post({ type: 'removeDoubleSpaces' })),
    vscode.commands.registerCommand('rt4vsc.markdown.toggleRibbon', async () => {
      const cfg = vscode.workspace.getConfiguration('rt4vsc.markdown');
      await cfg.update('ribbon', !cfg.get<boolean>('ribbon', true), vscode.ConfigurationTarget.Global);
    }),
    vscode.commands.registerCommand('rt4vsc.markdown.toggleLineNumbers', async () => {
      const cfg = vscode.workspace.getConfiguration('rt4vsc.markdown');
      await cfg.update('lineNumbers', !cfg.get<boolean>('lineNumbers', false), vscode.ConfigurationTarget.Global);
    }),
    vscode.commands.registerCommand('rt4vsc.markdown.back', async () => {
      const r = provider.activeReader();
      if (r) await provider.goBack(r);
    }),
    vscode.commands.registerCommand('rt4vsc.markdown.forward', async () => {
      const r = provider.activeReader();
      if (r) await provider.goForward(r);
    }),
  );
}
