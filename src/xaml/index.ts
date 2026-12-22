import * as vscode from 'vscode';
import { findDotnet } from './dotnet';
import { createClient } from './server';
import { registerCommands } from './commands';
import type { LanguageClient } from 'vscode-languageclient/node';

let client: LanguageClient | undefined;
export const getClient = (): LanguageClient | undefined => client;

/**
 * RT4VSC activates every tweak together (for example when the Zotero view opens), so the .NET
 * language server starts lazily: only once a XAML document is open in a trusted workspace.
 * Highlighting comes from the grammar and needs none of this.
 */
export async function activate(context: vscode.ExtensionContext): Promise<void> {
  // Pure client-side commands (no language server involvement) - registered before the .NET
  // runtime check so they still work in degraded mode.
  registerCommands(context);

  let starting: Promise<void> | undefined;
  const ensureStarted = (): Promise<void> | undefined => {
    if (starting || !vscode.workspace.isTrusted) return starting;
    starting = startServer(context).catch((err) => {
      starting = undefined;
      void vscode.window.showErrorMessage(`RT4VSC XAML: the language server failed to start: ${err?.message ?? err}`);
    });
    return starting;
  };
  const isXaml = (doc: vscode.TextDocument) => doc.languageId === 'xaml' && doc.uri.scheme === 'file';

  context.subscriptions.push(
    vscode.workspace.onDidOpenTextDocument((doc) => {
      if (isXaml(doc)) void ensureStarted();
    }),
    vscode.workspace.onDidGrantWorkspaceTrust(() => {
      if (vscode.workspace.textDocuments.some(isXaml)) void ensureStarted();
    }),
  );
  if (vscode.workspace.textDocuments.some(isXaml)) await ensureStarted();
}

async function startServer(context: vscode.ExtensionContext): Promise<void> {
  const dotnet = await findDotnet();
  if (!dotnet) {
    void vscode.window.showWarningMessage(
      'RT4VSC XAML: .NET runtime not found — highlighting and scaffolding still work; ' +
      'language features need the .NET 8+ runtime.',
      'Get .NET'
    ).then(choice => {
      if (choice) void vscode.env.openExternal(vscode.Uri.parse('https://dotnet.microsoft.com/download'));
    });
    return; // degraded mode: grammar + commands only
  }
  client = createClient(context, dotnet);
  await client.start();
}

export function deactivate(): Thenable<void> | undefined {
  return client?.stop().catch(() => undefined);
}
