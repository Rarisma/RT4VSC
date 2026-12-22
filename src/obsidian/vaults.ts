import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { Vault, findVaultRoot } from './vault';

export interface VaultChange {
  vault: Vault;
  file: string;
  kind: 'create' | 'change' | 'delete';
}

/** Every vault the reader has touched, each with a watcher that keeps its file list current. */
export class Vaults implements vscode.Disposable {
  private readonly byRoot = new Map<string, Vault>();
  private readonly rootOfDir = new Map<string, string | null>();
  private readonly disposables: vscode.Disposable[] = [];
  private readonly changed = new vscode.EventEmitter<VaultChange>();
  readonly onDidChange = this.changed.event;

  /** The vault holding this file, or undefined when it isn't inside one. */
  forFile(file: string): Vault | undefined {
    const dir = path.dirname(file);
    let root = this.rootOfDir.get(dir);
    if (root === undefined) {
      root = findVaultRoot(file) ?? null;
      this.rootOfDir.set(dir, root);
    }
    return root ? this.get(root) : undefined;
  }

  /** Forgets which folders were found to be outside a vault, after one becomes a vault. */
  forgetLookups(): void {
    this.rootOfDir.clear();
  }

  /** For notes opened in the reader by hand outside any vault: treat their folder as one. */
  forFileOrFolder(file: string): Vault {
    return this.forFile(file) ?? this.get(path.dirname(file));
  }

  /** A note's current text: an open editor's (possibly unsaved) contents, else the file on disk. */
  read(file: string): string | undefined {
    const doc = vscode.workspace.textDocuments.find((d) => d.uri.scheme === 'file' && d.uri.fsPath === file);
    if (doc) return doc.getText();
    try {
      return fs.readFileSync(file, 'utf8');
    } catch {
      return undefined;
    }
  }

  private get(root: string): Vault {
    let vault = this.byRoot.get(root);
    if (vault) return vault;
    vault = new Vault(root);
    this.byRoot.set(root, vault);
    const v = vault;
    const watcher = vscode.workspace.createFileSystemWatcher(new vscode.RelativePattern(vscode.Uri.file(root), '**/*'));
    const fire = (kind: VaultChange['kind']) => (uri: vscode.Uri) => {
      const rel = path.relative(root, uri.fsPath);
      if (rel.split(path.sep).some((part) => part.startsWith('.'))) return; // .obsidian, .git, .trash
      if (kind !== 'change') v.invalidate();
      this.changed.fire({ vault: v, file: uri.fsPath, kind });
    };
    this.disposables.push(
      watcher,
      watcher.onDidCreate(fire('create')),
      watcher.onDidChange(fire('change')),
      watcher.onDidDelete(fire('delete')),
    );
    return vault;
  }

  dispose(): void {
    this.disposables.forEach((d) => d.dispose());
    this.changed.dispose();
  }
}
