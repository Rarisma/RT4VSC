// The features people can turn off, each with an `rt4vsc.<feature>.enabled` setting. One that's off is
// never started (src/extension.ts), and package.json hides its views, commands, menu items and keys
// with the same setting (src/test/manifest.test.ts checks that none are missed).
import * as vscode from 'vscode';

export const FEATURES = {
  markdown: 'Markdown',
  zotero: 'Zotero',
  pdf: 'the PDF viewer',
  xaml: 'XAML',
  tmux: 'tmux',
  pi: 'Pi',
  browser: 'browser links',
} as const;
export type Feature = keyof typeof FEATURES;

const setting = (f: Feature) => vscode.workspace.getConfiguration('rt4vsc').get<boolean>(`${f}.enabled`, true);
const running = new Map<Feature, boolean>();

/** Whether a feature is on in this window. Changing its setting takes effect when the window reloads. */
export function isOn(f: Feature): boolean {
  if (!running.has(f)) running.set(f, setting(f));
  return running.get(f)!;
}

/** Offers a reload when a feature's setting no longer matches what this window is running. */
export function watchFeatures(context: vscode.ExtensionContext): void {
  const all = Object.keys(FEATURES) as Feature[];
  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration(async (e) => {
      const changed = all.filter((f) => e.affectsConfiguration(`rt4vsc.${f}.enabled`) && setting(f) !== isOn(f));
      if (!changed.length) return;
      const what = changed.map((f) => `turn ${FEATURES[f]} ${setting(f) ? 'on' : 'off'}`).join(' and ');
      const pick = await vscode.window.showInformationMessage(`Reload the window to ${what}.`, 'Reload Window');
      if (pick) await vscode.commands.executeCommand('workbench.action.reloadWindow');
    }),
  );
}

/**
 * Stands in for a custom editor whose feature is off. VS Code still lists it in "Reopen Editor With…"
 * and restores its tabs, and would wait forever for an editor that never comes.
 */
export function registerOffEditor(context: vscode.ExtensionContext, viewType: string, feature: Feature, reopenAsText: boolean): void {
  context.subscriptions.push(
    vscode.window.registerCustomEditorProvider(viewType, {
      openCustomDocument: (uri): vscode.CustomDocument => ({ uri, dispose() {} }),
      async resolveCustomEditor(doc, panel) {
        panel.webview.options = { enableCommandUris: ['workbench.action.reopenWithEditor', 'workbench.action.openSettings'] };
        const settings = encodeURIComponent(JSON.stringify([`rt4vsc.${feature}.enabled`]));
        panel.webview.html = `<!DOCTYPE html><html><head><meta http-equiv="Content-Security-Policy" content="default-src 'none'"></head><body>
<p>RT4VSC: ${FEATURES[feature]} is turned off.</p>
<p><a href="command:workbench.action.reopenWithEditor">Open with another editor</a> or <a href="command:workbench.action.openSettings?${settings}">turn it on</a>.</p>
</body></html>`;
        if (!reopenAsText) return;
        const { viewColumn, active } = panel;
        // After this returns: VS Code finishes opening this tab before it can be replaced.
        setTimeout(async () => {
          await vscode.commands.executeCommand('vscode.openWith', doc.uri, 'default', { viewColumn, preserveFocus: !active });
          panel.dispose();
        }, 0);
      },
    } satisfies vscode.CustomReadonlyEditorProvider),
  );
}
