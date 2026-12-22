// "Export Note…": a vault note to DOCX, ODT, LaTeX or PDF through Pandoc. export.ts turns the
// Obsidian markdown into Pandoc's (links, embeds, callouts, highlights); this runs pandoc.
import { spawn } from 'child_process';
import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { toPandocMarkdown } from './export';
import { Vaults } from './vaults';

export type ExportFormat = 'docx' | 'odt' | 'latex' | 'pdf';

export const FORMATS: Record<ExportFormat, { label: string; ext: string; detail: string }> = {
  docx: { label: 'Word (.docx)', ext: 'docx', detail: 'Editable in Word, with comments and track changes' },
  odt: { label: 'OpenDocument (.odt)', ext: 'odt', detail: 'LibreOffice Writer' },
  latex: { label: 'LaTeX (.tex)', ext: 'tex', detail: 'A standalone .tex file' },
  pdf: { label: 'PDF', ext: 'pdf', detail: 'Typeset with LaTeX (or Typst), whichever is installed' },
};

/** Where GUI-launched VS Code may not look (its PATH often lacks Homebrew and TeX). */
const EXTRA_DIRS = ['/opt/homebrew/bin', '/usr/local/bin', '/Library/TeX/texbin', '/usr/bin', path.join(process.env.HOME ?? '', '.cargo/bin')];
export const PDF_ENGINES = ['xelatex', 'lualatex', 'tectonic', 'pdflatex', 'typst'];

/** The full path of a program on PATH (or in the usual install folders), if there is one. */
export function findProgram(name: string, env: NodeJS.ProcessEnv = process.env): string | undefined {
  if (path.isAbsolute(name)) return fs.existsSync(name) ? name : undefined;
  const dirs = [...(env.PATH ?? '').split(path.delimiter), ...EXTRA_DIRS].filter(Boolean);
  const exts = process.platform === 'win32' ? ['.exe', '.cmd', ''] : [''];
  for (const d of dirs) {
    for (const e of exts) {
      const p = path.join(d, name + e);
      try {
        fs.accessSync(p, fs.constants.X_OK);
        return p;
      } catch {
        /* next */
      }
    }
  }
  return undefined;
}

/** Pandoc's command line for one export. */
export function pandocArgs(
  format: ExportFormat,
  out: string,
  opts: { resourcePath: string[]; bibliography: boolean; pdfEngine?: string; extra: string[] },
): string[] {
  const args = ['--from=markdown', `--output=${out}`, `--resource-path=${opts.resourcePath.join(path.delimiter)}`];
  if (format === 'latex') args.push('--to=latex', '--standalone');
  if (format === 'pdf') {
    args.push('--to=pdf');
    if (opts.pdfEngine) args.push(`--pdf-engine=${opts.pdfEngine}`);
  }
  if (opts.bibliography) args.push('--citeproc');
  return [...args, ...opts.extra];
}

function run(cmd: string, args: string[], input: string, cwd: string, env: NodeJS.ProcessEnv): Promise<{ code: number; stderr: string }> {
  return new Promise((resolve, reject) => {
    const p = spawn(cmd, args, { cwd, env });
    let stderr = '';
    p.stderr.on('data', (d) => (stderr += d));
    p.on('error', reject);
    p.on('close', (code) => resolve({ code: code ?? -1, stderr }));
    p.stdin.end(input);
  });
}

let output: vscode.OutputChannel | undefined;
const log = () => (output ??= vscode.window.createOutputChannel('RT4VSC Export'));

export async function exportNote(vaults: Vaults, uri: vscode.Uri | undefined, format?: ExportFormat): Promise<void> {
  const target = uri ?? activeNote();
  if (!target || !/\.md$/i.test(target.fsPath)) {
    void vscode.window.showWarningMessage('Open a markdown note to export it.');
    return;
  }
  if (!format) {
    const pick = await vscode.window.showQuickPick(
      (Object.keys(FORMATS) as ExportFormat[]).map((f) => ({ ...FORMATS[f], format: f })),
      { title: `Export ${path.basename(target.fsPath)}` },
    );
    if (!pick) return;
    format = pick.format;
  }
  const cfg = vscode.workspace.getConfiguration('rt4vsc.markdown.export');
  const pandoc = findProgram(cfg.get<string>('pandocPath', '') || 'pandoc');
  if (!pandoc) {
    const pick = await vscode.window.showErrorMessage('Exporting needs Pandoc, which isn\'t installed (on a Mac: `brew install pandoc`).', 'Pandoc Install Page');
    if (pick) void vscode.env.openExternal(vscode.Uri.parse('https://pandoc.org/installing.html'));
    return;
  }
  let pdfEngine: string | undefined;
  if (format === 'pdf') {
    const wanted = cfg.get<string>('pdfEngine', '');
    pdfEngine = wanted ? findProgram(wanted) ?? wanted : PDF_ENGINES.map((e) => findProgram(e)).find(Boolean);
    if (!pdfEngine) {
      void vscode.window.showErrorMessage(
        'PDF export needs a LaTeX install (e.g. `brew install --cask mactex-no-gui`, or the smaller `brew install tectonic`) or Typst (`brew install typst`).',
      );
      return;
    }
  }

  const doc = vscode.workspace.textDocuments.find((d) => d.uri.toString() === target.toString()) ?? (await vscode.workspace.openTextDocument(target));
  const file = target.fsPath;
  const vault = vaults.forFileOrFolder(file);
  const converted = toPandocMarkdown(doc.getText(), file, {
    resolve: (link, from) => vault.resolve(link, from),
    read: (f) => (f === file ? doc.getText() : vaults.read(f)),
  });

  const defaultOut = vscode.Uri.file(file.replace(/\.md$/i, '.' + FORMATS[format].ext));
  const dest = await vscode.window.showSaveDialog({ defaultUri: defaultOut, filters: { [FORMATS[format].label]: [FORMATS[format].ext] }, title: 'Export Note' });
  if (!dest) return;

  const resourcePath = [...new Set([path.dirname(file), vault.root, ...converted.resources.map((r) => path.dirname(r))])];
  const front = /^---\r?\n([\s\S]*?)\r?\n(?:---|\.\.\.)[ \t]*(?:\r?\n|$)/.exec(converted.markdown)?.[1] ?? '';
  const bibliography = /^bibliography\s*:/m.test(front);
  const args = pandocArgs(format, dest.fsPath, { resourcePath, bibliography, pdfEngine, extra: cfg.get<string[]>('pandocArgs', []) });
  // Pandoc finds the PDF engine (and LaTeX its own tools) on PATH, so make sure their folders are on it.
  const env = { ...process.env, PATH: [...new Set([...(process.env.PATH ?? '').split(path.delimiter), ...EXTRA_DIRS])].join(path.delimiter) };

  const ch = log();
  ch.appendLine(`[${new Date().toLocaleTimeString()}] ${path.basename(file)} → ${dest.fsPath}`);
  converted.warnings.forEach((w) => ch.appendLine(`  warning: ${w}`));
  const result = await vscode.window.withProgress(
    { location: vscode.ProgressLocation.Notification, title: `Exporting ${path.basename(file)} to ${FORMATS[format].label}…` },
    () => run(pandoc, args, converted.markdown, path.dirname(file), env),
  );
  if (result.stderr.trim()) ch.appendLine(result.stderr.trim().replace(/^/gm, '  pandoc: '));
  if (result.code !== 0) {
    ch.show(true);
    void vscode.window.showErrorMessage(`Export failed (pandoc exited with ${result.code}). Details are in the "RT4VSC Export" output.`);
    return;
  }
  const note = converted.warnings.length ? ` (${converted.warnings.length} warning${converted.warnings.length > 1 ? 's' : ''}; see the "RT4VSC Export" output)` : '';
  const pick = await vscode.window.showInformationMessage(`Exported ${path.basename(dest.fsPath)}${note}.`, 'Open', 'Reveal');
  if (pick === 'Open') void vscode.env.openExternal(dest);
  if (pick === 'Reveal') void vscode.commands.executeCommand('revealFileInOS', dest);
}

/** The note in the active tab: a text editor or an Obsidian editor. */
function activeNote(): vscode.Uri | undefined {
  const input = vscode.window.tabGroups.activeTabGroup.activeTab?.input;
  if (input instanceof vscode.TabInputText || input instanceof vscode.TabInputCustom) return input.uri;
  return vscode.window.activeTextEditor?.document.uri;
}
