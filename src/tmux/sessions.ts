// tmux session listing (pure parsing + a thin execFile wrapper), kept free of vscode for tests.
import { execFile } from 'child_process';

export interface TmuxSession {
  name: string;
  windows: number;
  /** Number of clients attached right now (another terminal, another VS Code window...). */
  attached: number;
  created: Date;
  /** Command running in the active pane, e.g. "python". */
  command: string;
}

export const LIST_FORMAT = '#{session_name}\t#{session_windows}\t#{session_attached}\t#{session_created}\t#{pane_current_command}';

export function parseSessions(out: string): TmuxSession[] {
  return out
    .split('\n')
    .filter((l) => l.trim())
    .map((l) => {
      const [name, windows, attached, created, command = ''] = l.split('\t');
      return {
        name,
        windows: Number(windows) || 0,
        attached: Number(attached) || 0,
        created: new Date((Number(created) || 0) * 1000),
        command,
      };
    });
}

/** Running tmux sessions; [] when tmux isn't installed or no server is running. */
export function listSessions(tmux = 'tmux'): Promise<TmuxSession[]> {
  return new Promise((resolve) => {
    execFile(tmux, ['list-sessions', '-F', LIST_FORMAT], { timeout: 3000 }, (err, stdout) => {
      resolve(err ? [] : parseSessions(stdout));
    });
  });
}

export function killSession(name: string, tmux = 'tmux'): Promise<boolean> {
  return new Promise((resolve) => execFile(tmux, ['kill-session', '-t', `=${name}`], { timeout: 3000 }, (err) => resolve(!err)));
}

/** "3h", "2d" — how long ago a session was started. */
export function age(created: Date, now = new Date()): string {
  const s = Math.max(0, (now.getTime() - created.getTime()) / 1000);
  if (s < 60) return 'just now';
  if (s < 3600) return `${Math.floor(s / 60)}m`;
  if (s < 86400) return `${Math.floor(s / 3600)}h`;
  return `${Math.floor(s / 86400)}d`;
}
