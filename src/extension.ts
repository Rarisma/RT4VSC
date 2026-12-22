// RT4VSC entry point. Each tweak lives in its own folder under src/ and exposes activate()
// (and optionally deactivate()).
import type * as vscode from 'vscode';
import * as browser from './browser';
import { Feature, isOn, registerOffEditor, watchFeatures } from './features';
import * as obsidian from './obsidian';
import { VIEW_TYPE as MARKDOWN_VIEW_TYPE } from './obsidian/reader';
import * as pdf from './pdf';
import * as pi from './pi';
import * as setup from './setup';
import * as tmux from './tmux';
import * as xaml from './xaml';
import * as zotero from './zotero';

interface Tweak {
  name: string;
  /** The feature whose `enabled` setting turns this off; without one it always runs. */
  feature?: Feature;
  activate: (ctx: vscode.ExtensionContext) => Promise<void> | void;
  /** Runs instead of activate() when the feature is off. */
  whenOff?: (ctx: vscode.ExtensionContext) => void;
  deactivate?: () => Thenable<void> | void;
}

const tweaks: Tweak[] = [
  { name: 'zotero', feature: 'zotero', activate: zotero.activate },
  { name: 'xaml', feature: 'xaml', activate: xaml.activate, deactivate: xaml.deactivate },
  { name: 'obsidian', feature: 'markdown', activate: obsidian.activate, whenOff: (ctx) => registerOffEditor(ctx, MARKDOWN_VIEW_TYPE, 'markdown', true) },
  { name: 'tmux', feature: 'tmux', activate: tmux.activate },
  { name: 'pi', feature: 'pi', activate: pi.activate },
  { name: 'pdf', feature: 'pdf', activate: pdf.activate, whenOff: (ctx) => registerOffEditor(ctx, pdf.VIEW_TYPE, 'pdf', false) },
  { name: 'browser', feature: 'browser', activate: browser.activate },
  { name: 'setup', activate: setup.activate },
];

export async function activate(context: vscode.ExtensionContext): Promise<void> {
  watchFeatures(context);
  // One tweak failing to start shouldn't take the others down with it.
  await Promise.all(
    tweaks.map(async (t) => {
      try {
        await (!t.feature || isOn(t.feature) ? t.activate(context) : t.whenOff?.(context));
      } catch (e) {
        console.error(`[RT4VSC] ${t.name} failed to activate:`, e);
      }
    }),
  );
}

export async function deactivate(): Promise<void> {
  await Promise.all(tweaks.map(async (t) => t.deactivate?.()));
}
