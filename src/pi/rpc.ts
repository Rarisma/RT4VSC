// Pi's RPC mode (`pi --mode rpc`): JSONL commands on stdin, responses and session events on stdout.
// Pure Node (no vscode) so it can be tested against a fake pi. See Pi's docs/rpc.md.
import { ChildProcessWithoutNullStreams, spawn } from 'child_process';
import { EventEmitter } from 'events';

export interface PiRecord {
  type: string;
  [key: string]: unknown;
}

export interface PiResponse extends PiRecord {
  type: 'response';
  id?: string;
  command: string;
  success: boolean;
  data?: unknown;
  error?: string;
}

export interface PiProcessOptions {
  command: string;
  args: string[];
  cwd: string;
  env?: Record<string, string>;
  log?: (line: string) => void;
}

/**
 * Splits a byte stream into JSONL records on LF only. Node's readline also splits on U+2028/9,
 * which are legal inside JSON strings, so Pi's docs say not to use it.
 */
export class JsonlSplitter {
  private buf = '';
  constructor(private readonly onRecord: (line: string) => void) {}
  push(chunk: string): void {
    this.buf += chunk;
    let i: number;
    while ((i = this.buf.indexOf('\n')) >= 0) {
      let line = this.buf.slice(0, i);
      this.buf = this.buf.slice(i + 1);
      if (line.endsWith('\r')) line = line.slice(0, -1);
      if (line.trim()) this.onRecord(line);
    }
  }
}

/**
 * One running `pi --mode rpc` process.
 * Events: 'event' (PiRecord: session events and extension_ui_request), 'exit' (code, signal), 'stderr' (text).
 */
export class PiProcess extends EventEmitter {
  private proc?: ChildProcessWithoutNullStreams;
  private nextId = 1;
  private readonly waiting = new Map<string, { resolve: (r: PiResponse) => void; reject: (e: Error) => void }>();
  private exited = false;

  constructor(private readonly opts: PiProcessOptions) {
    super();
  }

  get running(): boolean {
    return !!this.proc && !this.exited;
  }

  start(): void {
    const { command, args, cwd, env, log } = this.opts;
    log?.(`spawn: ${command} ${args.join(' ')}  (cwd=${cwd})`);
    const proc = spawn(command, args, { cwd, env: { ...process.env, ...env }, stdio: ['pipe', 'pipe', 'pipe'] });
    this.proc = proc;
    proc.stdout.setEncoding('utf8');
    proc.stderr.setEncoding('utf8');
    const split = new JsonlSplitter((line) => this.onLine(line));
    proc.stdout.on('data', (d: string) => split.push(d));
    proc.stderr.on('data', (d: string) => {
      log?.(`[pi] ${d.trimEnd()}`);
      this.emit('stderr', d);
    });
    proc.stdin.on('error', (e) => log?.(`stdin error: ${e.message}`));
    proc.on('error', (e) => {
      this.exited = true;
      const err = new Error(`Couldn't start "${command}": ${e.message}`);
      this.failAll(err);
      this.emit('exit', null, null, err);
    });
    proc.on('exit', (code, signal) => {
      this.exited = true;
      log?.(`pi exited: code=${code} signal=${signal}`);
      this.failAll(new Error(`Pi exited${code !== null ? ` (code ${code})` : signal ? ` (${signal})` : ''}`));
      this.emit('exit', code, signal);
    });
  }

  private onLine(line: string): void {
    let rec: PiRecord;
    try {
      rec = JSON.parse(line) as PiRecord;
    } catch {
      this.opts.log?.(`unparsable stdout: ${line.slice(0, 200)}`);
      return;
    }
    if (rec.type === 'response') {
      const r = rec as PiResponse;
      const w = r.id ? this.waiting.get(r.id) : undefined;
      if (w && r.id) {
        this.waiting.delete(r.id);
        w.resolve(r);
        return;
      }
      if (!r.success) this.opts.log?.(`unmatched error response: ${r.command}: ${r.error}`);
      return;
    }
    this.emit('event', rec);
  }

  private failAll(e: Error): void {
    for (const w of this.waiting.values()) w.reject(e);
    this.waiting.clear();
  }

  /** Writes a record without waiting for anything (extension_ui_response). */
  send(rec: PiRecord): void {
    if (!this.proc || this.exited) throw new Error('Pi is not running');
    this.proc.stdin.write(JSON.stringify(rec) + '\n');
  }

  /** Sends a command and resolves with its response's data; rejects with Pi's error message. */
  async request<T = unknown>(type: string, fields: Record<string, unknown> = {}): Promise<T> {
    const r = await this.requestRaw(type, fields);
    if (!r.success) throw new Error(r.error || `${type} failed`);
    return r.data as T;
  }

  requestRaw(type: string, fields: Record<string, unknown> = {}): Promise<PiResponse> {
    if (!this.proc || this.exited) return Promise.reject(new Error('Pi is not running'));
    const id = `c${this.nextId++}`;
    return new Promise((resolve, reject) => {
      this.waiting.set(id, { resolve, reject });
      this.proc!.stdin.write(JSON.stringify({ ...fields, id, type }) + '\n');
    });
  }

  /** Asks Pi to shut down (closing stdin), killing it if it hasn't gone after a grace period. */
  dispose(): void {
    const proc = this.proc;
    if (!proc || this.exited) return;
    try {
      proc.stdin.end();
    } catch {
      /* already closed */
    }
    const t = setTimeout(() => {
      if (!this.exited) proc.kill();
    }, 3000);
    t.unref?.();
  }
}
