// Pure helpers for the Pi chat webview (no DOM): tool summaries, patch parsing, fuzzy filtering.

export interface ToolSummary {
  icon: string;
  verb: string;
  target?: string;
  /** File to open when the target is clicked. */
  path?: string;
  line?: number;
  meta?: string;
  metaClass?: string;
}

const str = (v: unknown) => (typeof v === 'string' ? v : undefined);
const oneLine = (s: string, n = 120) => {
  const l = s.replace(/\s+/g, ' ').trim();
  return l.length > n ? l.slice(0, n - 1) + '…' : l;
};

/** One-line description of a tool call for its card header. */
export function summarizeTool(name: string, args: Record<string, any> = {}, details?: any, counts?: { add: number; del: number }): ToolSummary {
  const p = str(args.path);
  switch (name) {
    case 'read': {
      const offset = typeof args.offset === 'number' ? args.offset : undefined;
      const limit = typeof args.limit === 'number' ? args.limit : undefined;
      const meta = offset !== undefined ? `L${offset}${limit ? `–${offset + limit - 1}` : '+'}` : limit ? `first ${limit} lines` : undefined;
      return { icon: 'eye', verb: 'Read', target: p, path: p, line: offset, meta };
    }
    case 'edit': {
      const n = Array.isArray(args.edits) ? args.edits.length : 0;
      const meta = counts ? `+${counts.add} −${counts.del}` : n > 1 ? `${n} edits` : undefined;
      return { icon: 'edit', verb: 'Edit', target: p, path: p, line: typeof details?.firstChangedLine === 'number' ? details.firstChangedLine : undefined, meta, metaClass: 'counts' };
    }
    case 'write': {
      const lines = typeof args.content === 'string' ? args.content.split('\n').length : undefined;
      return { icon: 'new-file', verb: 'Write', target: p, path: p, meta: lines ? `${lines} lines` : undefined };
    }
    case 'bash': {
      const cmd = str(args.command) ?? '';
      const code = details?.exit_code ?? details?.exitCode;
      return {
        icon: 'terminal',
        verb: '$',
        target: oneLine(cmd, 160),
        meta: typeof code === 'number' && code !== 0 ? `exit ${code}` : undefined,
        metaClass: 'bad',
      };
    }
    case 'grep':
      return { icon: 'search', verb: 'Grep', target: `${str(args.pattern) ?? ''}${p ? `  in ${p}` : ''}` };
    case 'find':
      return { icon: 'search', verb: 'Find', target: `${str(args.pattern) ?? ''}${p ? `  in ${p}` : ''}` };
    case 'ls':
      return { icon: 'folder', verb: 'List', target: p ?? '.', path: p };
    default: {
      // Extension/MCP tools: name plus the first short string argument.
      const first = Object.values(args).find((v) => typeof v === 'string' && v.length < 200) as string | undefined;
      return { icon: 'tools', verb: name, target: first ? oneLine(first, 100) : undefined };
    }
  }
}

/** The text a tool result (or partial result) carries. */
export function toolOutputText(result: any): string {
  if (!result) return '';
  if (typeof result === 'string') return result;
  const content = Array.isArray(result.content) ? result.content : [];
  return content
    .filter((c: any) => c?.type === 'text' && typeof c.text === 'string')
    .map((c: any) => c.text)
    .join('\n');
}

export interface PatchLine {
  kind: 'header' | 'hunk' | 'add' | 'del' | 'ctx';
  text: string;
  oldLine?: number;
  newLine?: number;
}

/** Parses a unified diff into display lines with old/new line numbers. */
export function parsePatch(patch: string): PatchLine[] {
  const out: PatchLine[] = [];
  let oldN = 0;
  let newN = 0;
  for (const raw of patch.split('\n')) {
    if (raw.startsWith('---') || raw.startsWith('+++') || raw.startsWith('diff ') || raw.startsWith('index ') || raw.startsWith('Index:') || raw.startsWith('===')) {
      out.push({ kind: 'header', text: raw });
      continue;
    }
    const hunk = /^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@(.*)$/.exec(raw);
    if (hunk) {
      oldN = Number(hunk[1]);
      newN = Number(hunk[2]);
      out.push({ kind: 'hunk', text: raw });
      continue;
    }
    if (raw.startsWith('\\')) continue; // "\ No newline at end of file"
    if (raw.startsWith('+')) out.push({ kind: 'add', text: raw.slice(1), newLine: newN++ });
    else if (raw.startsWith('-')) out.push({ kind: 'del', text: raw.slice(1), oldLine: oldN++ });
    else if (raw.startsWith(' ') || (raw === '' && out.length && out[out.length - 1].kind !== 'header')) {
      out.push({ kind: 'ctx', text: raw.slice(1), oldLine: oldN++, newLine: newN++ });
    }
  }
  // A trailing empty context line is just the patch's final newline.
  const last = out[out.length - 1];
  if (last && last.kind === 'ctx' && last.text === '') out.pop();
  return out;
}

export function countPatch(patch: string): { add: number; del: number } {
  let add = 0;
  let del = 0;
  for (const l of parsePatch(patch)) {
    if (l.kind === 'add') add++;
    else if (l.kind === 'del') del++;
  }
  return { add, del };
}

/**
 * Filters and ranks items by a query: exact prefix, then word/segment prefix, then subsequence.
 * Empty query keeps the original order.
 */
export function filterFuzzy<T>(items: T[], query: string, key: (t: T) => string): T[] {
  const q = query.toLowerCase();
  if (!q) return items.slice();
  const scored: { t: T; s: number }[] = [];
  for (const t of items) {
    const k = key(t).toLowerCase();
    const base = k.split('/').pop() ?? k;
    let s = -1;
    if (base.startsWith(q)) s = 1000 - base.length;
    else if (k.startsWith(q)) s = 900 - k.length;
    else if (new RegExp(`(^|[\\s/:._-])${q.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}`).test(k)) s = 800 - k.length;
    else if (k.includes(q)) s = 600 - k.length;
    else {
      let i = 0;
      for (const ch of k) if (ch === q[i]) i++;
      if (i === q.length) s = 300 - k.length;
    }
    if (s > -1) scored.push({ t, s: s - k.length / 1000 }); // ties: shorter paths first
  }
  return scored.sort((a, b) => b.s - a.s).map((x) => x.t);
}
