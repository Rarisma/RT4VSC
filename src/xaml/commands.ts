import * as vscode from 'vscode';
import * as fs from 'fs';
import { detectFrameworks, newFromTemplate, type ScaffoldKind } from './scaffold';

// foo.xaml <-> foo.xaml.cs, and Avalonia's foo.axaml <-> foo.axaml.cs. A pure client feature (no
// language server round-trip), so it has to keep working in degraded mode too (see extension.ts:
// registerCommands runs before the .NET runtime check, on both the early-return and the normal path).
const XAML_SUFFIXES = ['.xaml', '.axaml'];

function codeBehindTargetFor(currentPath: string): string | undefined {
  for (const suffix of XAML_SUFFIXES) {
    if (currentPath.endsWith(suffix + '.cs')) {
      return currentPath.slice(0, -'.cs'.length);
    }
    if (currentPath.endsWith(suffix)) {
      return currentPath + '.cs';
    }
  }
  return undefined;
}

async function switchCodeBehind(): Promise<void> {
  const currentPath = vscode.window.activeTextEditor?.document.uri.fsPath;
  const targetPath = currentPath ? codeBehindTargetFor(currentPath) : undefined;
  if (!targetPath) {
    return;
  }

  try {
    const document = await vscode.workspace.openTextDocument(vscode.Uri.file(targetPath));
    await vscode.window.showTextDocument(document);
  } catch {
    void vscode.window.showInformationMessage('No code-behind file found.');
  }
}

// Scaffolding commands (New Page / UserControl / ResourceDictionary) are also pure client-side
// (templates ship in the .vsix under resources/xaml/templates/, resolved via context.asAbsolutePath), so they
// register here alongside switchCodeBehind and work in degraded mode too.
function registerScaffoldCommand(
  context: vscode.ExtensionContext,
  command: string,
  kind: ScaffoldKind
): vscode.Disposable {
  return vscode.commands.registerCommand(command, (uri?: vscode.Uri) =>
    newFromTemplate(kind, uri, context)
  );
}

export function registerCommands(context: vscode.ExtensionContext): void {
  context.subscriptions.push(
    vscode.commands.registerCommand('rt4vsc.xaml.switchCodeBehind', switchCodeBehind),
    registerScaffoldCommand(context, 'rt4vsc.xaml.newPage', 'Page'),
    registerScaffoldCommand(context, 'rt4vsc.xaml.newUserControl', 'UserControl'),
    registerScaffoldCommand(context, 'rt4vsc.xaml.newResourceDictionary', 'ResourceDictionary'),
    registerScaffoldCommand(context, 'rt4vsc.xaml.avalonia.newWindow', 'AvaloniaWindow'),
    registerScaffoldCommand(context, 'rt4vsc.xaml.avalonia.newUserControl', 'AvaloniaUserControl'),
    registerScaffoldCommand(context, 'rt4vsc.xaml.avalonia.newResourceDictionary', 'AvaloniaResourceDictionary'),
    registerScaffoldCommand(context, 'rt4vsc.xaml.avalonia.newStyles', 'AvaloniaStyles')
  );

  void updateFrameworkContext();
  const csprojWatcher = vscode.workspace.createFileSystemWatcher('**/*.{csproj,axaml}');
  context.subscriptions.push(
    csprojWatcher,
    csprojWatcher.onDidCreate(() => void updateFrameworkContext()),
    csprojWatcher.onDidChange(() => void updateFrameworkContext()),
    vscode.workspace.onDidChangeWorkspaceFolders(() => void updateFrameworkContext())
  );
}

const EXCLUDED_DIRS = '**/{bin,obj,node_modules,.git}/**';

/**
 * Sets the `rt4vsc.xaml.showUno` / `rt4vsc.xaml.showAvalonia` context keys the explorer context menu's
 * scaffolding entries are gated on, so an Avalonia workspace gets Avalonia scaffolds and an Uno one
 * keeps the original three. The command palette always lists every command.
 */
async function updateFrameworkContext(): Promise<void> {
  try {
    const [axaml, csprojs] = await Promise.all([
      vscode.workspace.findFiles('**/*.axaml', EXCLUDED_DIRS, 1),
      vscode.workspace.findFiles('**/*.csproj', EXCLUDED_DIRS, 200),
    ]);
    const texts = await Promise.all(
      csprojs.map(uri => fs.promises.readFile(uri.fsPath, 'utf8').catch(() => ''))
    );
    const { avalonia, uno } = detectFrameworks(texts, axaml.length > 0);
    await vscode.commands.executeCommand('setContext', 'rt4vsc.xaml.showAvalonia', avalonia);
    await vscode.commands.executeCommand('setContext', 'rt4vsc.xaml.showUno', uno);
  } catch {
    // Leave the defaults: the Uno entries show (see package.json's when clauses).
  }
}
