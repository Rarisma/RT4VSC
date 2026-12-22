// The optional private add-on: features built in from a git-ignored private/ folder when there is one
// (see "Private add-on" in CONTRIBUTING.md). Public builds have none, and `addon` is undefined.
import type * as vscode from 'vscode';
import addon from 'rt4vsc-private/host';

/** One open markdown editor, as an add-on sees it. */
export interface AddonView {
  /** Sends a message to the editor's webview. Its type must start with "addon:". */
  post(msg: { type: `addon:${string}`; [key: string]: unknown }): void;
}

export interface AddonEditor {
  views(): Iterable<AddonView>;
  /** Whether the built-in spell checker is on. */
  spellCheckOn(): boolean;
}

export interface Addon {
  activate(context: vscode.ExtensionContext, editor: AddonEditor): void;
  /** A webview has loaded and is listening. */
  viewReady(view: AddonView): void;
  /** A message whose type starts with "addon:" from an editor's webview. */
  onMessage(view: AddonView, msg: { type: string; [key: string]: unknown }): Promise<void> | void;
  /** Extra word lists for the spell checker (file paths). */
  wordLists?(context: vscode.ExtensionContext): string[];
  /** Extra rows for Check Setup. */
  setupItems?(context: vscode.ExtensionContext): Promise<(vscode.QuickPickItem & { run?: () => unknown })[]>;
}

export { addon };
