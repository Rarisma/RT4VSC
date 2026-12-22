// What files looked like before Pi changed them, so each edit can be diffed and reverted. Pi writes
// files itself; we take a snapshot when an edit/write tool starts (before it touches the file).
import * as vscode from 'vscode';

export const BEFORE_SCHEME = 'rt4vsc-pi-before';

interface Snapshot {
  file: string;
  /** Contents before the change; null when the file didn't exist (a new file). */
  before: string | null;
}

export class Snapshots implements vscode.TextDocumentContentProvider {
  /** Per tool call: the file and its contents just before that call. */
  private readonly byCall = new Map<string, Snapshot>();
  /** Per prompt: each file's contents before the first change in that run. */
  private readonly runStart = new Map<string, string | null>();

  async capture(callId: string, file: string): Promise<void> {
    const before = await readCurrent(file);
    this.byCall.set(callId, { file, before });
    if (!this.runStart.has(file)) this.runStart.set(file, before);
  }

  /** A new prompt starts a new "changes in this run" set. */
  newRun(): void {
    this.runStart.clear();
  }

  has(callId: string): boolean {
    return this.byCall.has(callId);
  }

  get(callId: string): Snapshot | undefined {
    return this.byCall.get(callId);
  }

  /** Files changed since the current run started, with their original contents. */
  runChanges(): Snapshot[] {
    return [...this.runStart.entries()].map(([file, before]) => ({ file, before }));
  }

  clear(): void {
    this.byCall.clear();
    this.runStart.clear();
  }

  provideTextDocumentContent(uri: vscode.Uri): string {
    const q = new URLSearchParams(uri.query);
    const call = q.get('call');
    const snap = call ? this.byCall.get(call) : undefined;
    if (snap) return snap.before ?? '';
    const run = this.runStart.get(uri.fsPath);
    return run ?? '';
  }

  /** Opens VS Code's diff editor: before the change ↔ the file as it is now. */
  async showDiff(callId: string | undefined, file: string): Promise<void> {
    const left = vscode.Uri.from({ scheme: BEFORE_SCHEME, path: vscode.Uri.file(file).path, query: callId ? `call=${callId}` : 'run=1' });
    const right = vscode.Uri.file(file);
    const name = file.split(/[\\/]/).pop();
    const snap = callId ? this.byCall.get(callId) : undefined;
    const label = snap?.before === null || (!callId && this.runStart.get(file) === null) ? 'new file' : callId ? 'before Pi' : 'before this run';
    await vscode.commands.executeCommand('vscode.diff', left, right, `${name} (${label} ↔ now)`, { preview: true });
  }

  /** Puts a file back the way it was before a call (or before the run); asks first. */
  async revert(callId: string | undefined, file: string): Promise<boolean> {
    const before = callId ? this.byCall.get(callId)?.before : this.runStart.get(file);
    if (before === undefined) return false;
    const name = file.split(/[\\/]/).pop();
    const what = before === null ? `delete ${name} (Pi created it)` : `restore ${name} to how it was before ${callId ? 'this change' : 'this run'}`;
    const ok = await vscode.window.showWarningMessage(`Revert: ${what}? Later changes to the file are lost.`, { modal: true }, 'Revert');
    if (ok !== 'Revert') return false;
    const uri = vscode.Uri.file(file);
    if (before === null) {
      await vscode.workspace.fs.delete(uri, { useTrash: true });
      return true;
    }
    // Through a WorkspaceEdit so an open editor updates in place (and it's undoable).
    const doc = vscode.workspace.textDocuments.find((d) => d.uri.toString() === uri.toString());
    if (doc) {
      const edit = new vscode.WorkspaceEdit();
      edit.replace(uri, new vscode.Range(0, 0, doc.lineCount, 0), before);
      await vscode.workspace.applyEdit(edit);
      await doc.save();
    } else {
      await vscode.workspace.fs.writeFile(uri, Buffer.from(before, 'utf8'));
    }
    return true;
  }
}

/** A file's current text: an open editor's buffer, else disk; null if it doesn't exist. */
async function readCurrent(file: string): Promise<string | null> {
  const uri = vscode.Uri.file(file);
  const doc = vscode.workspace.textDocuments.find((d) => d.uri.toString() === uri.toString());
  if (doc) return doc.getText();
  try {
    return Buffer.from(await vscode.workspace.fs.readFile(uri)).toString('utf8');
  } catch {
    return null;
  }
}
