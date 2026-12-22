// A markdown (GFM) table as rows of cells: read from its source, changed (rows, columns, alignment,
// cell text), and written back with the pipes lined up. Pure text in and out; the raw-source keys
// and the formatted-table editor (tables.ts) both work through it.
//
// Cells split on unescaped `|` only, as GFM does, so `[[note\|alias]]` and `a \| b` stay in one
// cell. A table inside a quote or list keeps its line prefix (`> `, indentation).

export type Align = 'none' | 'left' | 'center' | 'right';

export interface Table {
  /** Text before each line's first pipe that all lines share (`> `, indentation). */
  prefix: string;
  /** Row 0 is the header; the rest are body rows. Every row has `align.length` cells. */
  rows: string[][];
  align: Align[];
}

/** Splits a table line into trimmed cells on unescaped pipes, dropping the outer pipes. */
export function splitRow(line: string): string[] {
  const cells: string[] = [];
  let cur = '';
  for (let i = 0; i < line.length; i++) {
    const ch = line[i];
    if (ch === '\\' && i + 1 < line.length) {
      cur += ch + line[i + 1];
      i++;
    } else if (ch === '|') {
      cells.push(cur);
      cur = '';
    } else cur += ch;
  }
  cells.push(cur);
  const trimmed = cells.map((c) => c.trim());
  if (trimmed.length > 1 && trimmed[0] === '' && /^\s*\|/.test(line)) trimmed.shift();
  if (trimmed.length > 1 && trimmed[trimmed.length - 1] === '' && /(^|[^\\])\|\s*$/.test(line)) trimmed.pop();
  return trimmed;
}

function alignOf(cell: string): Align {
  const c = cell.trim();
  const l = c.startsWith(':');
  const r = c.endsWith(':') && c.length > 1;
  return l && r ? 'center' : l ? 'left' : r ? 'right' : 'none';
}

const DELIMITER = /^\s*:?-+:?\s*$/;

/** The shared prefix of the lines: leading spaces and quote markers before the first pipe. */
function commonPrefix(lines: string[]): string {
  const each = lines.map((l) => /^[ \t>]*/.exec(l)![0]);
  let p = each[0] ?? '';
  for (const e of each) while (!e.startsWith(p)) p = p.slice(0, -1);
  return p;
}

/** Reads a table, or null when the text isn't one (no delimiter row under the header). */
export function parseTable(src: string): Table | null {
  const lines = src.replace(/\r\n/g, '\n').split('\n');
  while (lines.length && !lines[lines.length - 1].trim()) lines.pop();
  if (lines.length < 2) return null;
  const prefix = commonPrefix(lines);
  const body = lines.map((l) => l.slice(prefix.length));
  const header = splitRow(body[0]);
  const delim = splitRow(body[1]);
  if (!delim.length || !delim.every((c) => DELIMITER.test(c))) return null;
  const cols = header.length;
  const fit = (cells: string[]) => Array.from({ length: cols }, (_, i) => cells[i] ?? '');
  return {
    prefix,
    align: fit(delim).map((c) => alignOf(c || '---')),
    rows: [fit(header), ...body.slice(2).map((l) => fit(splitRow(l)))],
  };
}

/** Display width of a cell: characters, with wide (CJK, emoji) ones counting double. */
export function textWidth(s: string): number {
  let w = 0;
  for (const ch of s) w += /[ᄀ-ᅟ⺀-꓏가-힣豈-﫿︰-﹏＀-｠￠-￦\u{1f300}-\u{1faff}]/u.test(ch) ? 2 : 1;
  return w;
}

function widths(t: Table): number[] {
  return t.align.map((_, c) => Math.max(3, ...t.rows.map((r) => textWidth(r[c]))));
}

function pad(s: string, w: number, a: Align): string {
  const gap = w - textWidth(s);
  if (a === 'right') return ' '.repeat(gap) + s;
  if (a === 'center') return ' '.repeat(Math.floor(gap / 2)) + s + ' '.repeat(Math.ceil(gap / 2));
  return s + ' '.repeat(gap);
}

function delimiter(w: number, a: Align): string {
  if (a === 'left') return ':' + '-'.repeat(w - 1);
  if (a === 'right') return '-'.repeat(w - 1) + ':';
  if (a === 'center') return ':' + '-'.repeat(w - 2) + ':';
  return '-'.repeat(w);
}

/** Writes the table with every column padded to the same width. */
export function formatTable(t: Table): string {
  const w = widths(t);
  const line = (cells: string[]) => `${t.prefix}| ${cells.join(' | ')} |`;
  const out = [line(t.rows[0].map((c, i) => pad(c, w[i], t.align[i]))), line(t.align.map((a, i) => delimiter(w[i], a)))];
  for (const r of t.rows.slice(1)) out.push(line(r.map((c, i) => pad(c, w[i], t.align[i]))));
  return out.join('\n');
}

/** Where cell (row, col)'s text sits in formatTable's output: line index (the delimiter is line 1,
 * so body row r is on line r + 1) and the character range of the text within that line. */
export function cellSpan(t: Table, row: number, col: number): { line: number; from: number; to: number } {
  const w = widths(t);
  const padded = t.rows[row].map((c, i) => pad(c, w[i], t.align[i]));
  let at = t.prefix.length + 2; // "| "
  for (let c = 0; c < col; c++) at += padded[c].length + 3; // cell, " | "
  const text = t.rows[row][col];
  const lead = padded[col].length - padded[col].trimStart().length;
  const from = at + (text ? lead : 0);
  return { line: row === 0 ? 0 : row + 1, from, to: from + text.length };
}

/** Which cell a character offset on a table line falls in. Row -1 is the delimiter row. */
export function cellAt(lineText: string, lineIndex: number, offset: number): { row: number; col: number } {
  const row = lineIndex === 0 ? 0 : lineIndex === 1 ? -1 : lineIndex - 1;
  const start = /^[ \t>]*/.exec(lineText)![0].length;
  let col = lineText[start] === '|' ? -1 : 0;
  for (let i = start; i < Math.min(offset, lineText.length); i++) {
    if (lineText[i] === '\\') i++;
    else if (lineText[i] === '|') col++;
  }
  return { row, col: Math.max(0, col) };
}

/** Makes typed text safe for a cell: pipes escaped (so they don't split it), one line. */
export function escapeCell(text: string): string {
  let out = '';
  const flat = text.replace(/\r?\n/g, ' ');
  for (let i = 0; i < flat.length; i++) {
    if (flat[i] === '\\' && i + 1 < flat.length) {
      out += flat[i] + flat[i + 1];
      i++;
    } else out += flat[i] === '|' ? '\\|' : flat[i];
  }
  return out.trim();
}

const clone = (t: Table): Table => ({ prefix: t.prefix, align: [...t.align], rows: t.rows.map((r) => [...r]) });

export function setCell(t: Table, row: number, col: number, text: string): Table {
  const n = clone(t);
  n.rows[row][col] = escapeCell(text);
  return n;
}

/** Adds an empty body row at index `at` (1 = first body row). */
export function insertRow(t: Table, at: number): Table {
  const n = clone(t);
  n.rows.splice(Math.max(1, Math.min(at, n.rows.length)), 0, n.align.map(() => ''));
  return n;
}

/** Removes a body row; the header row stays. */
export function deleteRow(t: Table, row: number): Table {
  if (row < 1) return t;
  const n = clone(t);
  n.rows.splice(row, 1);
  return n;
}

export function insertColumn(t: Table, at: number): Table {
  const n = clone(t);
  const i = Math.max(0, Math.min(at, n.align.length));
  n.align.splice(i, 0, 'none');
  n.rows.forEach((r) => r.splice(i, 0, ''));
  return n;
}

/** Removes a column; the last one stays (a table needs one). */
export function deleteColumn(t: Table, col: number): Table {
  if (t.align.length <= 1) return t;
  const n = clone(t);
  n.align.splice(col, 1);
  n.rows.forEach((r) => r.splice(col, 1));
  return n;
}

export function setAlign(t: Table, col: number, a: Align): Table {
  const n = clone(t);
  n.align[col] = a;
  return n;
}

/** A new table of `rows` rows (the header included) by `cols` columns. */
export function newTable(rows: number, cols: number, prefix = ''): Table {
  const header = Array.from({ length: cols }, (_, i) => `Column ${i + 1}`);
  return {
    prefix,
    align: header.map(() => 'none' as Align),
    rows: [header, ...Array.from({ length: Math.max(1, rows - 1) }, () => header.map(() => ''))],
  };
}
