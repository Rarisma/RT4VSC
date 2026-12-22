// The editor used to be called "Obsidian": its settings were rt4vsc.obsidian.* and its view type
// rt4vsc.obsidian.reader. Renamed Markdown (RT4VSC), this moves what's left under the old names:
//  - settings still set as rt4vsc.obsidian.*, user and workspace, are copied to rt4vsc.markdown.*
//    unless the new name already has a value there. VS Code refuses to write settings no extension
//    declares, so the old entries can't be removed for you; they show dimmed in settings.json.
//  - workbench.editorAssociations entries naming the old view type are pointed at the new one.
//  - tabs restored with the old view type are reopened in the editor.
import * as vscode from 'vscode';

const OLD = 'rt4vsc.obsidian.';
const NEW = 'rt4vsc.markdown.';
export const OLD_VIEW_TYPE = 'rt4vsc.obsidian.reader';

const targets = [
  ['globalValue', vscode.ConfigurationTarget.Global],
  ['workspaceValue', vscode.ConfigurationTarget.Workspace],
] as const;

async function tryUpdate(config: vscode.WorkspaceConfiguration, key: string, value: unknown, target: vscode.ConfigurationTarget) {
  if (target === vscode.ConfigurationTarget.Workspace && !vscode.workspace.workspaceFolders) return;
  try {
    await config.update(key, value, target);
  } catch (e) {
    console.warn(`RT4VSC: couldn't update ${key}`, e);
  }
}

export async function migrateSettings(context: vscode.ExtensionContext, viewType: string): Promise<void> {
  const declared = [context.extension.packageJSON?.contributes?.configuration ?? []]
    .flat()
    .flatMap((section: { properties?: Record<string, unknown> }) => Object.keys(section.properties ?? {}))
    .filter((key: string) => key.startsWith(NEW));
  const config = vscode.workspace.getConfiguration();
  for (const key of declared) {
    const before = config.inspect(OLD + key.slice(NEW.length));
    const now = config.inspect(key);
    for (const [field, target] of targets) {
      const value = before?.[field];
      if (value !== undefined && now?.[field] === undefined) await tryUpdate(config, key, value, target);
    }
  }

  const associations = config.inspect<Record<string, string>>('workbench.editorAssociations');
  for (const [field, target] of targets) {
    const map = associations?.[field];
    if (!map || !Object.values(map).includes(OLD_VIEW_TYPE)) continue;
    const fixed = Object.fromEntries(Object.entries(map).map(([glob, id]) => [glob, id === OLD_VIEW_TYPE ? viewType : id]));
    await tryUpdate(config, 'workbench.editorAssociations', fixed, target);
  }
}

/** Reopens tabs VS Code restored with the old view type in the renamed editor, in the same place. */
export async function reopenOldTabs(viewType: string): Promise<void> {
  for (const group of vscode.window.tabGroups.all) {
    for (const tab of group.tabs) {
      if (!(tab.input instanceof vscode.TabInputCustom) || tab.input.viewType !== OLD_VIEW_TYPE) continue;
      const uri = tab.input.uri;
      await vscode.commands.executeCommand('vscode.openWith', uri, viewType, {
        viewColumn: group.viewColumn,
        preserveFocus: !tab.isActive,
        preview: tab.isPreview,
      });
      await vscode.window.tabGroups.close(tab);
    }
  }
}
