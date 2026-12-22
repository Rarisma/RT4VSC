import * as assert from 'assert';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';

const VIEW = 'rt4vsc.markdown.editor';
const root = () => vscode.workspace.workspaceFolders![0].uri.fsPath;
const home = () => vscode.Uri.file(path.join(root(), 'Home.md'));
const other = () => vscode.Uri.file(path.join(root(), 'Sub', 'Other.md'));

const tabs = () => vscode.window.tabGroups.all.flatMap((g) => g.tabs);
const readerTabs = (u: vscode.Uri) =>
  tabs().filter((t) => t.input instanceof vscode.TabInputCustom && t.input.viewType === VIEW && t.input.uri.fsPath === u.fsPath);
const textTabs = (u: vscode.Uri) => tabs().filter((t) => t.input instanceof vscode.TabInputText && t.input.uri.fsPath === u.fsPath);
const active = () => vscode.window.tabGroups.activeTabGroup.activeTab?.input;

async function until(what: string, check: () => boolean, ms = 8000): Promise<void> {
  const end = Date.now() + ms;
  while (Date.now() < end) {
    if (check()) return;
    await new Promise((r) => setTimeout(r, 100));
  }
  assert.fail(`timed out waiting for: ${what}\ntabs: ${tabs().map((t) => t.label + ':' + (t.input as any)?.constructor?.name).join(', ')}`);
}
const activeIsReader = (u: vscode.Uri) => {
  const i = active();
  return i instanceof vscode.TabInputCustom && i.viewType === VIEW && i.uri.fsPath === u.fsPath;
};

suite('obsidian reader', () => {
  suiteSetup(async () => {
    await vscode.commands.executeCommand('workbench.action.closeAllEditors');
  });

  test('a vault note opened as text switches to the reader', async () => {
    await vscode.window.showTextDocument(home(), { preview: false });
    await until('reader for Home is active', () => activeIsReader(home()));
    await until('text tab for Home closed', () => textTabs(home()).length === 0);
  });

  test('Cmd+E toggles to the text editor and back', async () => {
    await vscode.commands.executeCommand('rt4vsc.markdown.toggleMode');
    await until('text editor for Home', () => vscode.window.activeTextEditor?.document.uri.fsPath === home().fsPath);
    await until('reader closed', () => readerTabs(home()).length === 0);
    await new Promise((r) => setTimeout(r, 800)); // must NOT bounce back to the reader
    assert.strictEqual(readerTabs(home()).length, 0, 'source mode was overridden');

    await vscode.commands.executeCommand('rt4vsc.markdown.toggleMode');
    await until('reader again', () => activeIsReader(home()));
    await until('text tab closed', () => textTabs(home()).length === 0);
  });

  test('following a link replaces the tab; back and forward work', async () => {
    await vscode.commands.executeCommand('rt4vsc.markdown.followLink', other().fsPath, 'Part');
    await until('Other is active', () => activeIsReader(other()));
    await until('Home tab replaced', () => readerTabs(home()).length === 0);

    await vscode.commands.executeCommand('rt4vsc.markdown.back');
    await until('back to Home', () => activeIsReader(home()));
    await until('Other closed', () => readerTabs(other()).length === 0);

    await vscode.commands.executeCommand('rt4vsc.markdown.forward');
    await until('forward to Other', () => activeIsReader(other()));

    await vscode.commands.executeCommand('rt4vsc.markdown.followLink', home().fsPath, undefined, true);
    await until('new tab for Home', () => activeIsReader(home()));
    assert.strictEqual(readerTabs(other()).length, 1, 'new-tab link closed the original');
  });

  test('undo while the Obsidian editor is active undoes the note edit', async () => {
    await vscode.commands.executeCommand('workbench.action.closeAllEditors');
    await vscode.commands.executeCommand('vscode.openWith', home(), VIEW);
    await until('reader active', () => activeIsReader(home()));
    const doc = await vscode.workspace.openTextDocument(home());
    const before = doc.getText();
    const edit = new vscode.WorkspaceEdit();
    edit.insert(home(), new vscode.Position(0, 0), 'XYZ ');
    assert.ok(await vscode.workspace.applyEdit(edit));
    assert.ok(doc.getText().startsWith('XYZ '));
    await vscode.commands.executeCommand('undo');
    await until('edit undone', () => doc.getText() === before);
    assert.ok(activeIsReader(home()), 'undo should not leave the Obsidian editor');
  });

  test('"Reopen Editor With… Text Editor" is respected, not bounced back', async () => {
    await vscode.commands.executeCommand('vscode.openWith', home(), 'default');
    await until('text editor for Home', () => vscode.window.activeTextEditor?.document.uri.fsPath === home().fsPath);
    await new Promise((r) => setTimeout(r, 1000));
    assert.strictEqual(vscode.window.activeTextEditor?.document.uri.fsPath, home().fsPath, 'bounced back to the Obsidian editor');
    await vscode.commands.executeCommand('workbench.action.closeAllEditors');
  });

  test('tmux and insert commands are registered', async () => {
    const all = await vscode.commands.getCommands(true);
    for (const c of ['rt4vsc.tmux.open', 'rt4vsc.tmux.refresh', 'rt4vsc.markdown.insert.table', 'rt4vsc.markdown.find', 'rt4vsc.markdown.replace', 'rt4vsc.markdown.findNext', 'rt4vsc.markdown.findPrevious', 'rt4vsc.markdown.insert.task', 'rt4vsc.markdown.insert.bold']) {
      assert.ok(all.includes(c), `missing command ${c}`);
    }
  });

  test('the Pi chat view and its commands are registered', async () => {
    const all = await vscode.commands.getCommands(true);
    for (const c of ['rt4vsc.pi.focus', 'rt4vsc.pi.newChat', 'rt4vsc.pi.sessions', 'rt4vsc.pi.addSelection', 'rt4vsc.pi.addFile', 'rt4vsc.pi.changes', 'rt4vsc.pi.chat.focus']) {
      assert.ok(all.includes(c), `missing command ${c}`);
    }
  });

  test('opening the Pi chat starts the real pi (skipped if pi is not installed)', async function () {
    this.timeout(40000);
    const { execFileSync } = await import('child_process');
    try {
      execFileSync('pi', ['--version'], { stdio: 'ignore', timeout: 10000 });
    } catch {
      this.skip();
    }
    await vscode.commands.executeCommand('rt4vsc.pi.focus');
    let info: any;
    const end = Date.now() + 30000;
    while (Date.now() < end) {
      info = await vscode.commands.executeCommand('rt4vsc.pi.debugInfo');
      if (info?.running && info.sessionId) break;
      await new Promise((r) => setTimeout(r, 300));
    }
    assert.ok(info?.running, `pi didn't start: ${JSON.stringify(info)}`);
    assert.ok(info.sessionId, 'no session');
    assert.ok(info.model, 'no model reported');
  });

  test('settings and editor associations under the old rt4vsc.obsidian names move to rt4vsc.markdown', async () => {
    // The fixture vault's .vscode/settings.json sets rt4vsc.obsidian.fontSize to 17.
    const fontSize = () => vscode.workspace.getConfiguration('rt4vsc.markdown').inspect<number>('fontSize')?.workspaceValue;
    await until('fontSize copied to rt4vsc.markdown', () => fontSize() === 17);
    const assoc = () => vscode.workspace.getConfiguration('workbench').inspect<Record<string, string>>('editorAssociations')?.workspaceValue;
    await until('editor association points at the new view type', () => assoc()?.['*.migrationtest'] === VIEW);
    // Put the fixture back as it was, so the next run migrates again.
    await vscode.workspace.getConfiguration('rt4vsc.markdown').update('fontSize', undefined, vscode.ConfigurationTarget.Workspace);
    await vscode.workspace
      .getConfiguration('workbench')
      .update('editorAssociations', { '*.migrationtest': 'rt4vsc.obsidian.reader' }, vscode.ConfigurationTarget.Workspace);
  });

  test('getting started: commands are registered, and Use This Folder for Notes makes a vault', async () => {
    const all = await vscode.commands.getCommands(true);
    for (const c of ['rt4vsc.gettingStarted', 'rt4vsc.checkSetup', 'rt4vsc.markdown.useFolderForNotes']) {
      assert.ok(all.includes(c), c);
    }
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'rt4vsc-notes-'));
    await vscode.commands.executeCommand('rt4vsc.markdown.useFolderForNotes', vscode.Uri.file(dir));
    assert.ok(fs.statSync(path.join(dir, '.obsidian')).isDirectory());
    // Check Setup lists everything without throwing (its picker is then closed).
    await vscode.commands.executeCommand('rt4vsc.checkSetup');
    await vscode.commands.executeCommand('workbench.action.closeQuickOpen');
    fs.rmSync(dir, { recursive: true, force: true });
  });

  test('markdown outside a vault stays in the text editor', async () => {
    const outside = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'rt4vsc-')), 'plain.md');
    fs.writeFileSync(outside, '# plain\n');
    const uri = vscode.Uri.file(outside);
    await vscode.window.showTextDocument(uri, { preview: false });
    await new Promise((r) => setTimeout(r, 1000));
    assert.strictEqual(vscode.window.activeTextEditor?.document.uri.fsPath, uri.fsPath);
    assert.strictEqual(readerTabs(uri).length, 0);
  });
});
