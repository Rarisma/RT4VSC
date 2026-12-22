// Browser tweak: web links from notes, papers, Zotero and Pi open in VS Code's integrated browser
// instead of switching to Safari/Chrome, and a browser tab is one click or key away.
// Uses only the browser's public commands (workbench.action.browser.*), so no proposed API.
import * as vscode from 'vscode';
import { isOn } from '../features';
import { linkTarget } from './links';

const OPEN = 'workbench.action.browser.open';

let available: Promise<boolean> | undefined;
/** Whether this VS Code has the integrated browser (checked once). */
function hasBrowser(): Promise<boolean> {
  available ??= Promise.resolve(vscode.commands.getCommands(true)).then(
    (all) => all.includes(OPEN),
    () => false,
  );
  return available;
}

/**
 * Opens a link the way the user chose with `rt4vsc.browser.openLinks`: in the integrated browser
 * beside the current editor (default; later links reuse that side), in the active group, or in the
 * system browser. Falls back to the system browser if the feature is off, or the integrated browser
 * is missing or fails.
 * Links of any kind not listed in links.ts aren't opened; the address can be copied instead.
 */
export async function openLink(url: string): Promise<void> {
  const where = isOn('browser') ? vscode.workspace.getConfiguration('rt4vsc.browser').get<string>('openLinks') : 'external';
  const target = linkTarget(url, where);
  if (target === 'blocked') {
    const pick = await vscode.window.showWarningMessage(`RT4VSC doesn't open this kind of link: ${url.slice(0, 200)}`, 'Copy Link');
    if (pick === 'Copy Link') await vscode.env.clipboard.writeText(url);
    return;
  }
  if (target !== 'external' && (await hasBrowser())) {
    try {
      await vscode.commands.executeCommand(OPEN, { url, openToSide: target === 'beside' });
      return;
    } catch (e) {
      console.error('[RT4VSC] integrated browser failed, opening externally', e);
    }
  }
  await vscode.env.openExternal(vscode.Uri.parse(url));
}

export function activate(context: vscode.ExtensionContext): void {
  const register = (id: string, fn: (...args: any[]) => unknown) =>
    context.subscriptions.push(vscode.commands.registerCommand(id, fn));

  // New tab from anywhere (⌃⌘T): a browser tab in the current group with the address bar ready to
  // type into. Inside a browser tab VS Code's own ⌘T does the same.
  register('rt4vsc.browser.newTab', async () => {
    if (!(await hasBrowser())) {
      void vscode.window.showWarningMessage('This version of VS Code has no integrated browser. Update VS Code to use it.');
      return;
    }
    await vscode.commands.executeCommand(OPEN, {});
    await vscode.commands.executeCommand('workbench.action.browser.focusUrlInput');
  });

  register('rt4vsc.browser.openExternal', () => vscode.commands.executeCommand('workbench.action.browser.openExternal'));
}

