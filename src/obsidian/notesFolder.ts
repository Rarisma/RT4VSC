// "Use This Folder for Notes": makes a folder a vault (it gets a .obsidian/ folder, as Obsidian
// makes) so its notes open in Markdown (RT4VSC), and offers to start a note. Folders that are
// already Obsidian vaults need nothing; this is for people who never used Obsidian.
import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { findVaultRoot } from './vault';
import { Vaults } from './vaults';

/** The vault a folder is in or is, if any. */
export function vaultOf(folder: string): string | undefined {
  return findVaultRoot(path.join(folder, 'note.md'));
}

/** Vaults in the open workspace: each folder's own, or one level down (a "Notes" subfolder). */
export function workspaceVaults(): string[] {
  const found = new Set<string>();
  for (const f of vscode.workspace.workspaceFolders ?? []) {
    if (f.uri.scheme !== 'file') continue;
    const own = vaultOf(f.uri.fsPath);
    if (own) {
      found.add(own);
      continue;
    }
    let entries: fs.Dirent[] = [];
    try {
      entries = fs.readdirSync(f.uri.fsPath, { withFileTypes: true });
    } catch {
      /* unreadable: nothing to report */
    }
    for (const e of entries) {
      if (e.isDirectory() && !e.name.startsWith('.') && fs.existsSync(path.join(f.uri.fsPath, e.name, '.obsidian'))) found.add(path.join(f.uri.fsPath, e.name));
    }
  }
  return [...found];
}

async function pickFolder(given?: vscode.Uri): Promise<{ folder: vscode.Uri; inWorkspace: boolean } | undefined> {
  if (given instanceof vscode.Uri) return { folder: given, inWorkspace: !!vscode.workspace.getWorkspaceFolder(given) };
  const folders = (vscode.workspace.workspaceFolders ?? []).filter((f) => f.uri.scheme === 'file');
  if (folders.length === 1) return { folder: folders[0].uri, inWorkspace: true };
  if (folders.length > 1) {
    const pick = await vscode.window.showQuickPick(
      folders.map((f) => ({ label: f.name, description: f.uri.fsPath, uri: f.uri })),
      { title: 'Use Which Folder for Notes?' },
    );
    return pick && { folder: pick.uri, inWorkspace: true };
  }
  const chosen = await vscode.window.showOpenDialog({ canSelectFolders: true, canSelectFiles: false, openLabel: 'Use for Notes', title: 'Choose a Folder for Your Notes' });
  return chosen?.[0] && { folder: chosen[0], inWorkspace: false };
}

/** Creates a note at the vault root and opens it in the editor. */
async function newNote(root: vscode.Uri, viewType: string): Promise<void> {
  const name = (await vscode.window.showInputBox({ title: 'New Note', prompt: 'Note name', value: 'Untitled' }))?.trim().replace(/[\\/:]/g, '-');
  if (!name) return;
  let file = vscode.Uri.joinPath(root, `${name}.md`);
  for (let n = 2; fs.existsSync(file.fsPath); n++) file = vscode.Uri.joinPath(root, `${name} ${n}.md`);
  await vscode.workspace.fs.writeFile(file, Buffer.from(`# ${name}\n\n`));
  await vscode.commands.executeCommand('vscode.openWith', file, viewType, { preview: false });
}

export async function useFolderForNotes(vaults: Vaults, viewType: string, given?: vscode.Uri): Promise<void> {
  const picked = await pickFolder(given);
  if (!picked) return;
  const { folder, inWorkspace } = picked;
  const existing = vaultOf(folder.fsPath);
  if (existing) {
    const already = existing === folder.fsPath ? 'is already a notes folder' : `is inside the notes folder ${path.basename(existing)}`;
    void vscode.window
      .showInformationMessage(`${path.basename(folder.fsPath)} ${already}. Notes in it open in Markdown (RT4VSC).`, 'New Note')
      .then((choice) => (choice === 'New Note' ? newNote(vscode.Uri.file(existing), viewType) : undefined));
    return;
  }
  await vscode.workspace.fs.createDirectory(vscode.Uri.joinPath(folder, '.obsidian'));
  vaults.forgetLookups();

  if (!inWorkspace) {
    void vscode.window
      .showInformationMessage(`${path.basename(folder.fsPath)} is set up for notes. Open it to start writing.`, 'Open Folder', 'Add to Workspace')
      .then((choice) => {
        if (choice === 'Open Folder') void vscode.commands.executeCommand('vscode.openFolder', folder);
        else if (choice === 'Add to Workspace') vscode.workspace.updateWorkspaceFolders(vscode.workspace.workspaceFolders?.length ?? 0, 0, { uri: folder });
      });
    return;
  }

  // Notes already open as text in that folder switch over now, not on next open.
  for (const group of vscode.window.tabGroups.all) {
    for (const tab of group.tabs) {
      if (!(tab.input instanceof vscode.TabInputText) || tab.isDirty) continue;
      const file = tab.input.uri.fsPath;
      if (!file.toLowerCase().endsWith('.md') || !file.startsWith(folder.fsPath + path.sep)) continue;
      await vscode.commands.executeCommand('vscode.openWith', tab.input.uri, viewType, { viewColumn: group.viewColumn, preview: tab.isPreview });
      await vscode.window.tabGroups.close(tab);
    }
  }
  void vscode.window
    .showInformationMessage(`Notes in ${path.basename(folder.fsPath)} now open in Markdown (RT4VSC). Cmd+E (Ctrl+E) switches a note to plain text and back.`, 'New Note')
    .then((choice) => (choice === 'New Note' ? newNote(folder, viewType) : undefined));
}
