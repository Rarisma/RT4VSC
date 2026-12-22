// Getting started: the "Get Started with RT4VSC" walkthrough (package.json contributes.walkthroughs,
// steps in media/walkthrough/) and "Check Setup", which lists what's connected and installed, and
// types the install command for anything missing into a terminal.
import { execFile } from 'child_process';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';
import { PDF_ENGINES, findProgram } from '../obsidian/exporter';
import { workspaceVaults } from '../obsidian/notesFolder';
import { FEATURES, Feature, isOn } from '../features';
import { addon } from '../obsidian/addon';
import { findDotnet } from '../xaml/dotnet';
import { TOOLS, Tool, installFor, versionOf } from './tools';

export const WALKTHROUGH = 'rarisma.rt4vsc#rt4vsc.gettingStarted';
const ZOTERO_SECRET = 'rt4vsc.zotero.apiKey';

type Item = vscode.QuickPickItem & { run?: () => unknown };

function version(program: string, flag: string): Promise<string | undefined> {
  return new Promise((resolve) =>
    execFile(program, [flag], { timeout: 4000 }, (err, stdout) => resolve(err ? undefined : versionOf(String(stdout)))),
  );
}

/** Where a tool is, honouring the settings that point at it. */
async function locate(tool: Tool): Promise<{ path: string; label?: string } | undefined> {
  const cfg = vscode.workspace.getConfiguration('rt4vsc');
  switch (tool.id) {
    case 'pandoc': {
      const p = findProgram(cfg.get<string>('markdown.export.pandocPath', '') || 'pandoc');
      return p ? { path: p } : undefined;
    }
    case 'pdfEngine': {
      const wanted = cfg.get<string>('markdown.export.pdfEngine', '');
      for (const engine of wanted ? [wanted] : PDF_ENGINES) {
        const p = findProgram(engine);
        if (p) return { path: p, label: path.basename(engine) };
      }
      return undefined;
    }
    case 'tmux': {
      const p = findProgram(cfg.get<string>('tmux.path', 'tmux') || 'tmux');
      return p ? { path: p } : undefined;
    }
    case 'pi': {
      const p = findProgram(cfg.get<string>('pi.command', 'pi') || 'pi');
      return p ? { path: p } : undefined;
    }
    case 'dotnet': {
      const p = await findDotnet();
      return p ? { path: p } : undefined;
    }
  }
}

function typeInTerminal(command: string): void {
  const t = vscode.window.createTerminal('RT4VSC Setup');
  t.show();
  t.sendText(command, false); // typed, not run: you press Enter
}

async function checkSetup(context: vscode.ExtensionContext): Promise<void> {
  const pick = vscode.window.createQuickPick<Item>();
  pick.title = 'RT4VSC Setup';
  pick.placeholder = 'Checking…';
  pick.busy = true;
  pick.matchOnDescription = true;
  pick.show();

  const here = vscode.env.remoteName ? `on ${os.hostname()}` : 'on this computer';
  const items: Item[] = [];
  if (isOn('markdown')) {
    const vaults = workspaceVaults();
    items.push(
      vaults.length
        ? { label: '$(check) Notes folder', description: vaults.map((v) => path.basename(v)).join(', '), detail: 'Notes here open in Markdown (RT4VSC).' }
        : {
            label: '$(circle-large-outline) Notes folder',
            description: 'none in this workspace',
            detail: 'Select to choose a folder for your notes.',
            run: () => vscode.commands.executeCommand('rt4vsc.markdown.useFolderForNotes'),
          },
    );
  }
  if (isOn('zotero')) {
    items.push(
      (await context.secrets.get(ZOTERO_SECRET))
        ? { label: '$(check) Zotero', description: 'connected', run: () => vscode.commands.executeCommand('workbench.view.extension.rt4vsc-zotero') }
        : { label: '$(circle-large-outline) Zotero', description: 'not connected', detail: 'Select to enter a Zotero API key.', run: () => vscode.commands.executeCommand('rt4vsc.zotero.setApiKey') },
    );
  }
  if (isOn('markdown')) items.push(...((await addon?.setupItems?.(context)) ?? []));
  if (items.length) items.unshift({ label: 'Notes and papers', kind: vscode.QuickPickItemKind.Separator });

  const tools = TOOLS.filter((t) => isOn(t.feature));
  if (tools.length) items.push({ label: `Programs ${here}`, kind: vscode.QuickPickItemKind.Separator });
  for (const tool of tools) {
    const found = await locate(tool);
    if (found) {
      const v = tool.versionFlag ? await version(found.path, tool.versionFlag) : undefined;
      items.push({ label: `$(check) ${found.label ?? tool.name}${v ? ' ' + v : ''}`, description: found.path, detail: tool.enables });
      continue;
    }
    const install = installFor(tool, process.platform);
    items.push({
      label: `$(warning) ${tool.name}`,
      description: 'not found',
      detail: `Needed for ${tool.enables}.${install?.command ? ` Select to type "${install.command}" into a terminal.` : install?.url ? ' Select for install instructions.' : ''}`,
      run: install?.command ? () => typeInTerminal(install.command!) : install?.url ? () => vscode.env.openExternal(vscode.Uri.parse(install.url!)) : undefined,
    });
  }

  const off = (Object.keys(FEATURES) as Feature[]).filter((f) => !isOn(f));
  items.push(
    { label: 'Features', kind: vscode.QuickPickItemKind.Separator },
    {
      label: '$(settings-gear) Turn features on or off',
      description: off.length ? `off: ${off.map((f) => FEATURES[f]).join(', ')}` : 'all on',
      run: () => vscode.commands.executeCommand('workbench.action.openSettings', '@ext:rarisma.rt4vsc feature'),
    },
  );
  pick.items = items;
  pick.busy = false;
  pick.placeholder = 'Select an item to fix it';
  pick.onDidAccept(() => {
    const run = pick.selectedItems[0]?.run;
    pick.hide();
    void run?.();
  });
  pick.onDidHide(() => pick.dispose());
}

export function activate(context: vscode.ExtensionContext): void {
  context.subscriptions.push(
    vscode.commands.registerCommand('rt4vsc.gettingStarted', () => vscode.commands.executeCommand('workbench.action.openWalkthrough', WALKTHROUGH, false)),
    vscode.commands.registerCommand('rt4vsc.checkSetup', () => checkSetup(context)),
  );
}
