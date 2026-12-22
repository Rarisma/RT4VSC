// tmux tweak: a status bar item counting the tmux sessions on the machine VS Code's extensions run
// on (the remote, over Remote-SSH). Hidden when there are none. Click to attach in a terminal.
import * as vscode from 'vscode';
import { TmuxSession, age, killSession, listSessions } from './sessions';

const cfg = () => vscode.workspace.getConfiguration('rt4vsc.tmux');

export function activate(context: vscode.ExtensionContext): void {
  const item = vscode.window.createStatusBarItem('rt4vsc.tmux', vscode.StatusBarAlignment.Left, 50);
  item.name = 'tmux Sessions';
  item.command = 'rt4vsc.tmux.open';
  context.subscriptions.push(item);

  let sessions: TmuxSession[] = [];
  let timer: NodeJS.Timeout | undefined;

  const refresh = async () => {
    if (!cfg().get<boolean>('enabled', true)) {
      item.hide();
      return;
    }
    sessions = await listSessions(cfg().get<string>('path', 'tmux') || 'tmux');
    if (sessions.length === 0) {
      item.hide();
      return;
    }
    item.text = `$(terminal-tmux) ${sessions.length}`;
    const md = new vscode.MarkdownString(undefined, true);
    md.appendMarkdown(`**tmux** — ${sessions.length} session${sessions.length === 1 ? '' : 's'}\n\n`);
    for (const s of sessions) {
      md.appendMarkdown(
        `- \`${s.name}\`: ${s.windows} window${s.windows === 1 ? '' : 's'}, ${s.command || 'shell'}, started ${age(s.created)} ago` +
          `${s.attached ? ', attached' : ''}\n`,
      );
    }
    md.appendMarkdown('\nClick to attach');
    item.tooltip = md;
    item.show();
  };

  const schedule = () => {
    clearInterval(timer);
    // Poll while the window is focused; refresh once when it regains focus.
    if (!vscode.window.state.focused) return;
    const secs = Math.max(2, cfg().get<number>('refreshSeconds', 5));
    timer = setInterval(() => void refresh(), secs * 1000);
  };

  context.subscriptions.push(
    { dispose: () => clearInterval(timer) },
    vscode.window.onDidChangeWindowState((s) => {
      if (s.focused) void refresh();
      schedule();
    }),
    vscode.window.onDidCloseTerminal(() => void refresh()),
    vscode.workspace.onDidChangeConfiguration((e) => {
      if (e.affectsConfiguration('rt4vsc.tmux')) {
        void refresh();
        schedule();
      }
    }),
    vscode.commands.registerCommand('rt4vsc.tmux.open', () => pick()),
    vscode.commands.registerCommand('rt4vsc.tmux.refresh', () => refresh()),
  );
  void refresh();
  schedule();

  /** The VS Code terminal already attached to a session, if we opened one. */
  const terminalFor = (name: string) => vscode.window.terminals.find((t) => t.name === `tmux: ${name}`);

  function attach(name: string): void {
    const existing = terminalFor(name);
    if (existing) {
      existing.show();
      return;
    }
    const tmux = cfg().get<string>('path', 'tmux') || 'tmux';
    const term = vscode.window.createTerminal({
      name: `tmux: ${name}`,
      shellPath: tmux,
      shellArgs: ['attach-session', '-t', `=${name}`],
      iconPath: new vscode.ThemeIcon('terminal-tmux'),
    });
    term.show();
  }

  async function pick(): Promise<void> {
    await refresh();
    type Item = vscode.QuickPickItem & { session?: TmuxSession; action?: 'new' };
    const kill: vscode.QuickInputButton = { iconPath: new vscode.ThemeIcon('trash'), tooltip: 'Kill session' };
    const qp = vscode.window.createQuickPick<Item>();
    const build = () => {
      qp.items = [
        ...sessions.map<Item>((s) => ({
          label: `$(terminal-tmux) ${s.name}`,
          description: `${s.windows} window${s.windows === 1 ? '' : 's'}, ${s.command || 'shell'}`,
          detail: `Started ${age(s.created)} ago${s.attached ? ', attached elsewhere' : ''}${terminalFor(s.name) ? ', open in VS Code' : ''}`,
          session: s,
          buttons: [kill],
        })),
        { label: '', kind: vscode.QuickPickItemKind.Separator },
        { label: '$(add) New session…', action: 'new' },
      ];
    };
    build();
    qp.placeholder = 'Attach to a tmux session';
    qp.matchOnDescription = true;
    qp.onDidTriggerItemButton(async (e) => {
      const s = e.item.session;
      if (!s) return;
      const ok = await vscode.window.showWarningMessage(
        `Kill tmux session "${s.name}"? Anything running in it (${s.command || 'shell'}) will be stopped.`,
        { modal: true },
        'Kill Session',
      );
      if (ok !== 'Kill Session') return;
      await killSession(s.name, cfg().get<string>('path', 'tmux') || 'tmux');
      terminalFor(s.name)?.dispose();
      await refresh();
      build();
    });
    qp.onDidAccept(async () => {
      const chosen = qp.selectedItems[0];
      qp.hide();
      if (chosen?.session) return attach(chosen.session.name);
      if (chosen?.action === 'new') {
        const name = await vscode.window.showInputBox({
          prompt: 'Name for the new tmux session',
          validateInput: (v) => (/^[^.:\s]+$/.test(v) ? undefined : 'No spaces, dots or colons'),
        });
        if (!name) return;
        const tmux = cfg().get<string>('path', 'tmux') || 'tmux';
        const term = vscode.window.createTerminal({
          name: `tmux: ${name}`,
          shellPath: tmux,
          shellArgs: ['new-session', '-A', '-s', name],
          iconPath: new vscode.ThemeIcon('terminal-tmux'),
        });
        term.show();
        setTimeout(() => void refresh(), 1000);
      }
    });
    qp.onDidHide(() => qp.dispose());
    qp.show();
  }
}
