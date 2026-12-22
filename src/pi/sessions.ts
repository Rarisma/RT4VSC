// Pi's saved sessions for a working folder (~/.pi/agent/sessions/--<path>--/*.jsonl). There is no RPC
// command to list them, so they're read from disk. See Pi's docs/session-format.md.
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';

export interface SessionSummary {
  file: string;
  id: string;
  /** Display name (/name) if set, else undefined. */
  name?: string;
  /** First user prompt, trimmed to one line. */
  firstPrompt?: string;
  userMessages: number;
  created: Date;
  modified: Date;
}

/** `/Users/me/proj` → `--Users-me-proj--`, as Pi names its per-folder session directories. */
export function sessionDirName(cwd: string): string {
  return `--${cwd.replace(/^[/\\]+/, '').replace(/[/\\:]/g, '-')}--`;
}

export function sessionsRoot(env: NodeJS.ProcessEnv = process.env): string {
  return env.PI_CODING_AGENT_SESSION_DIR || path.join(os.homedir(), '.pi', 'agent', 'sessions');
}

function textOf(content: unknown): string {
  if (typeof content === 'string') return content;
  if (Array.isArray(content)) {
    return content
      .map((c) => (c && typeof c === 'object' && (c as { type?: string }).type === 'text' ? String((c as { text?: unknown }).text ?? '') : ''))
      .join(' ');
  }
  return '';
}

/** Reads one session file's header, name, first prompt and user-message count. */
export function summarize(file: string): SessionSummary | undefined {
  let text: string;
  let stat: fs.Stats;
  try {
    text = fs.readFileSync(file, 'utf8');
    stat = fs.statSync(file);
  } catch {
    return undefined;
  }
  let id = path.basename(file, '.jsonl').replace(/^.*_/, '');
  let created = stat.birthtime;
  let name: string | undefined;
  let firstPrompt: string | undefined;
  let userMessages = 0;
  for (const line of text.split('\n')) {
    // Cheap prefilter: session files hold big system prompts we don't need to parse.
    if (!line.startsWith('{"type":"session') && !(line.startsWith('{"type":"message"') && line.includes('"role":"user"'))) continue;
    let rec: Record<string, unknown>;
    try {
      rec = JSON.parse(line);
    } catch {
      continue;
    }
    if (rec.type === 'session') {
      if (typeof rec.id === 'string') id = rec.id;
      if (typeof rec.timestamp === 'string') created = new Date(rec.timestamp);
    } else if (rec.type === 'session_info') {
      name = typeof rec.name === 'string' && rec.name.trim() ? rec.name.trim() : undefined;
    } else if (rec.type === 'message') {
      const msg = rec.message as { role?: string; content?: unknown } | undefined;
      if (msg?.role !== 'user') continue;
      userMessages++;
      if (!firstPrompt) {
        const t = textOf(msg.content).replace(/\s+/g, ' ').trim();
        if (t) firstPrompt = t.length > 140 ? t.slice(0, 139) + '…' : t;
      }
    }
  }
  return { file, id, name, firstPrompt, userMessages, created, modified: stat.mtime };
}

/** Saved sessions for a folder, newest first. Sessions with no prompts are left out. */
export function listSessions(cwd: string, root = sessionsRoot(), limit = 100): SessionSummary[] {
  const dir = path.join(root, sessionDirName(cwd));
  let files: string[];
  try {
    files = fs.readdirSync(dir).filter((f) => f.endsWith('.jsonl'));
  } catch {
    return [];
  }
  return files
    .map((f) => path.join(dir, f))
    .map((f) => ({ f, m: fs.statSync(f).mtimeMs }))
    .sort((a, b) => b.m - a.m)
    .slice(0, limit)
    .map(({ f }) => summarize(f))
    .filter((s): s is SessionSummary => !!s && s.userMessages > 0);
}
