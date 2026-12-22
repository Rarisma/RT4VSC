// Every feature turned off (fixtures/workspace/.vscode/settings.json): nothing of RT4VSC's should run.
import * as assert from 'assert';
import * as path from 'path';
import * as vscode from 'vscode';

const root = () => vscode.workspace.workspaceFolders![0].uri.fsPath;
const file = (name: string) => vscode.Uri.file(path.join(root(), name));
const active = () => vscode.window.tabGroups.activeTabGroup.activeTab?.input;
const wait = (ms: number) => new Promise((r) => setTimeout(r, ms));
async function until(what: string, check: () => boolean, ms = 8000): Promise<void> {
  for (const end = Date.now() + ms; Date.now() < end; await wait(100)) if (check()) return;
  assert.fail(`timed out waiting for: ${what} (active: ${active()?.constructor?.name})`);
}
const isText = (u: vscode.Uri) => {
  const i = active();
  return i instanceof vscode.TabInputText && i.uri.fsPath === u.fsPath;
};

suite('every feature off', () => {
  suiteSetup(async () => {
    await vscode.extensions.getExtension('rarisma.rt4vsc')!.activate();
    await vscode.commands.executeCommand('workbench.action.closeAllEditors');
  });

  test("no feature's commands are registered", async () => {
    // Views register their own (rt4vsc.pi.chat.focus and so on) from the manifest; VS Code owns those.
    const views = /^rt4vsc\.(pi\.chat|zotero\.library)\./;
    const ours = (await vscode.commands.getCommands(true)).filter((c) => c.startsWith('rt4vsc.') && !views.test(c));
    assert.deepStrictEqual(ours.sort(), ['rt4vsc.checkSetup', 'rt4vsc.gettingStarted']);
  });

  test('a note in a notes folder stays in the text editor', async () => {
    await vscode.window.showTextDocument(file('Note.md'), { preview: false });
    await wait(1500);
    assert.ok(isText(file('Note.md')));
    await vscode.commands.executeCommand('workbench.action.closeAllEditors');
  });

  test('a note tab left over from the markdown editor turns into a text tab', async () => {
    await vscode.commands.executeCommand('vscode.openWith', file('Note.md'), 'rt4vsc.markdown.editor', { preview: false });
    await until('text tab', () => isText(file('Note.md')));
    await until('one tab', () => vscode.window.tabGroups.all.flatMap((g) => g.tabs).length === 1);
    await vscode.commands.executeCommand('workbench.action.closeAllEditors');
  });

  test('XAML has no language features', async () => {
    const doc = await vscode.window.showTextDocument(file('MainPage.xaml'));
    await wait(4000); // the server answers within this when it's on (test/xaml/integration)
    const symbols = await vscode.commands.executeCommand<unknown[]>('vscode.executeDocumentSymbolProvider', doc.document.uri);
    assert.ok(!symbols?.length, 'symbols came from somewhere');
  });
});
