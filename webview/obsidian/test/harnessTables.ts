// Dev-only, for the screenshot harness: renders a table part the harness didn't prerender (one a
// test just edited), so edits can be watched landing. Cells are shown as typed, not as markdown.
import { parseTable } from '../tableModel';

const esc = (s: string) => s.replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]!);

(window as unknown as { renderTablePart(src: string): string | undefined }).renderTablePart = (src) => {
  const t = parseTable(src);
  if (!t) return undefined;
  const style = (i: number) => (t.align[i] === 'none' ? '' : ` style="text-align:${t.align[i]}"`);
  const row = (cells: string[], tag: string) => `<tr>${cells.map((c, i) => `<${tag}${style(i)}>${esc(c.replace(/\\\|/g, '|'))}</${tag}>`).join('')}</tr>`;
  return `<table><thead>${row(t.rows[0], 'th')}</thead><tbody>${t.rows.slice(1).map((r) => row(r, 'td')).join('')}</tbody></table>`;
};
