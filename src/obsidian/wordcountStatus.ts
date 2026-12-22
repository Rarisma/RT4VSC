// Word counts in the status bar for the markdown note in the active tab: the whole note, the
// section the cursor is in, and the selection. The Obsidian editor's webview counts its own text
// (it has the cursor and selection) and reports here; text editors are counted here.
import * as vscode from 'vscode';
import { Analysis, analyse, countWords, sectionAt } from './wordcount';

/** What the status bar shows for one editor. */
export interface Counts {
  words: number;
  chars: number;
  section: { title: string; words: number } | null;
  selection: number | null;
}

export interface ReaderCounts {
  /** The Obsidian editor in the active tab, with what its webview last reported. */
  activeCounts(): { counts: Counts | undefined; uri: vscode.Uri; scrollTo(line: number): void } | undefined;
}

const fmt = (n: number) => n.toLocaleString();

export class WordCountStatus implements vscode.Disposable {
  private readonly item = vscode.window.createStatusBarItem('rt4vsc.markdown.wordCount', vscode.StatusBarAlignment.Right, 100);
  private readonly subs: vscode.Disposable[] = [];
  private timer: NodeJS.Timeout | undefined;
  private cached: { version: number; uri: string; analysis: Analysis } | undefined;

  constructor(private readonly readers: ReaderCounts) {
    this.item.name = 'Word Count';
    this.item.command = 'rt4vsc.markdown.wordCountDetails';
    this.subs.push(
      vscode.window.tabGroups.onDidChangeTabs(() => this.update()),
      vscode.window.tabGroups.onDidChangeTabGroups(() => this.update()),
      vscode.window.onDidChangeActiveTextEditor(() => this.update()),
      vscode.window.onDidChangeTextEditorSelection((e) => e.textEditor === vscode.window.activeTextEditor && this.schedule()),
      vscode.workspace.onDidChangeTextDocument((e) => e.document === vscode.window.activeTextEditor?.document && this.schedule()),
      vscode.workspace.onDidChangeConfiguration((e) => e.affectsConfiguration('rt4vsc.markdown.wordCount') && this.update()),
      vscode.commands.registerCommand('rt4vsc.markdown.wordCountDetails', () => this.details()),
    );
    this.update();
  }

  private schedule(): void {
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.update(), 200);
  }

  private textAnalysis(doc: vscode.TextDocument): Analysis {
    const key = doc.uri.toString();
    if (this.cached?.uri !== key || this.cached.version !== doc.version) {
      this.cached = { uri: key, version: doc.version, analysis: analyse(doc.getText().replace(/\r\n/g, '\n')) };
    }
    return this.cached.analysis;
  }

  /** Counts for the active tab, or undefined when it isn't a markdown note. */
  private current(): Counts | undefined {
    const reader = this.readers.activeCounts();
    if (reader) return reader.counts;
    const ed = vscode.window.activeTextEditor;
    if (!ed || ed.document.languageId !== 'markdown') return undefined;
    const a = this.textAnalysis(ed.document);
    const text = (r: vscode.Range) => ed.document.getText(r);
    const lf = (pos: vscode.Position) => ed.document.offsetAt(pos) - pos.line * (ed.document.eol === vscode.EndOfLine.CRLF ? 1 : 0);
    const sec = sectionAt(a, lf(ed.selection.active));
    const sel = ed.selections.some((s) => !s.isEmpty) ? ed.selections.reduce((n, s) => n + countWords(text(s)), 0) : null;
    return { words: a.words, chars: a.chars, section: sec ? { title: sec.title, words: sec.words } : null, selection: sel };
  }

  update(): void {
    const c = vscode.workspace.getConfiguration('rt4vsc.markdown').get<boolean>('wordCount', true) ? this.current() : undefined;
    if (!c) {
      this.item.hide();
      return;
    }
    const total = `${fmt(c.words)} word${c.words === 1 ? '' : 's'}`;
    this.item.text = (c.selection !== null ? `${fmt(c.selection)} of ${total}` : total) + (c.section ? ` (§ ${fmt(c.section.words)})` : '');
    const md = new vscode.MarkdownString();
    md.appendMarkdown(`**Note:** ${fmt(c.words)} words, ${fmt(c.chars)} characters`);
    if (c.section) md.appendMarkdown(`  \n**Section "${c.section.title.replace(/[\\`*_[\]]/g, '\\$&')}":** ${fmt(c.section.words)} words`);
    if (c.selection !== null) md.appendMarkdown(`  \n**Selection:** ${fmt(c.selection)} words`);
    md.appendMarkdown('  \n\nClick for every section.');
    this.item.tooltip = md;
    this.item.show();
  }

  /** Every section with its count; picking one goes there. */
  private async details(): Promise<void> {
    const reader = this.readers.activeCounts();
    const ed = vscode.window.activeTextEditor;
    const doc = reader
      ? vscode.workspace.textDocuments.find((d) => d.uri.toString() === reader.uri.toString())
      : ed?.document.languageId === 'markdown'
        ? ed.document
        : undefined;
    if (!doc) return;
    const a = this.textAnalysis(doc);
    type Item = vscode.QuickPickItem & { line?: number };
    const items: Item[] = [
      { label: '$(book) Whole note', description: `${fmt(a.words)} words, ${fmt(a.chars)} characters`, line: 0 },
      ...a.sections.map((s) => ({ label: `${' '.repeat(s.level - 1)}${s.title || '(untitled)'}`, description: `${fmt(s.words)} words`, line: s.line })),
    ];
    const pick = await vscode.window.showQuickPick(items, { title: 'Word Count', matchOnDescription: false });
    if (pick?.line === undefined) return;
    if (reader) return reader.scrollTo(pick.line);
    if (ed) {
      const pos = new vscode.Position(pick.line, 0);
      ed.selection = new vscode.Selection(pos, pos);
      ed.revealRange(new vscode.Range(pos, pos), vscode.TextEditorRevealType.AtTop);
    }
  }

  dispose(): void {
    clearTimeout(this.timer);
    this.item.dispose();
    this.subs.forEach((s) => s.dispose());
  }
}
