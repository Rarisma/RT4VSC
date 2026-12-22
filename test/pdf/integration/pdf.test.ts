import * as assert from 'assert';
import * as path from 'path';
import * as vscode from 'vscode';

const fixture = vscode.Uri.file(path.resolve(__dirname, '../fixtures/sample.pdf'));

async function until<T>(fn: () => Promise<T | undefined> | T | undefined, what: string, ms = 20000): Promise<T> {
  const end = Date.now() + ms;
  for (;;) {
    const v = await fn();
    if (v !== undefined) return v;
    if (Date.now() > end) throw new Error(`timed out waiting for ${what}`);
    await new Promise((r) => setTimeout(r, 200));
  }
}

const browserTabs = () =>
  vscode.window.tabGroups.all.flatMap((g) => g.tabs.filter((t) => !(t.input instanceof vscode.TabInputCustom) && !(t.input instanceof vscode.TabInputText)).map((t) => ({ t, col: g.viewColumn })));

suite('PDF reading status', () => {
  test('shows the page and the time left, stopping at References', async () => {
    await vscode.commands.executeCommand('vscode.openWith', fixture, 'rt4vsc.pdf.viewer');
    const st: any = await until(async () => {
      const s: any = await vscode.commands.executeCommand('rt4vsc.pdf.state');
      return s?.reading && s.status?.text?.includes('left') ? s : undefined;
    }, 'word counts');
    assert.deepStrictEqual(st.reading, { words: [400, 400, 400, 0], refsPage: 3 });
    assert.strictEqual(st.status.text, '$(book) 1 / 4 (6 min left)');
    assert.match(st.status.tooltip, /Counting stops at References on page 4/);

    await vscode.commands.executeCommand('rt4vsc.pdf.lastPage');
    const end: any = await until(async () => {
      const s: any = await vscode.commands.executeCommand('rt4vsc.pdf.state');
      return s?.page === 4 ? s : undefined;
    }, 'last page');
    assert.strictEqual(end.status.text, '$(book) 4 / 4 (done)');

    await vscode.workspace.getConfiguration('rt4vsc.pdf').update('readingSpeed', 100, vscode.ConfigurationTarget.Global);
    await vscode.commands.executeCommand('rt4vsc.pdf.firstPage');
    const slow: any = await until(async () => {
      const s: any = await vscode.commands.executeCommand('rt4vsc.pdf.state');
      return s?.page === 1 && s.status.text.includes('12 min') ? s : undefined;
    }, '100 wpm estimate');
    assert.strictEqual(slow.status.text, '$(book) 1 / 4 (12 min left)');
    await vscode.workspace.getConfiguration('rt4vsc.pdf').update('readingSpeed', undefined, vscode.ConfigurationTarget.Global);
  });
});

suite('Integrated browser', () => {
  // VS Code gained it after the oldest version we support; links open in the system browser there.
  suiteSetup(async function () {
    if (!(await vscode.commands.getCommands(true)).includes('workbench.action.browser.open')) this.skip();
  });

  test('the open command RT4VSC relies on opens a page beside the editor', async () => {
    const before = browserTabs().length;
    await vscode.commands.executeCommand('workbench.action.browser.open', { url: 'https://example.com/', openToSide: true });
    const tabs = await until(() => (browserTabs().length > before ? browserTabs() : undefined), 'browser tab');
    assert.ok(tabs.some((x) => x.col === vscode.ViewColumn.Two), `browser columns: ${tabs.map((x) => x.col)}`);
  });

  test('New Browser Tab opens another browser tab', async () => {
    const before = browserTabs().length;
    await vscode.commands.executeCommand('rt4vsc.browser.newTab');
    await until(() => (browserTabs().length > before ? true : undefined), 'new tab');
    // Escape closes the address picker it opened.
    await vscode.commands.executeCommand('workbench.action.closeQuickOpen');
  });
});
