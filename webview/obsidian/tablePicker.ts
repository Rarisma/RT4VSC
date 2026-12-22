// "Insert table": a grid to pick the size, as in Word. Hover (or the arrow keys) to size it, click
// (or Enter) to insert; the header row counts as a row. The table goes in lined up, with the first
// heading selected so typing replaces it.
import { EditorView } from '@codemirror/view';
import { insertTable } from './insert';

const MAX = 8;

let open: HTMLElement | null = null;

function close(view?: EditorView): void {
  open?.remove();
  open = null;
  window.removeEventListener('mousedown', onOutside, true);
  window.removeEventListener('scroll', onScroll, true);
  view?.focus();
}
function onOutside(e: MouseEvent): void {
  if (!(e.target as HTMLElement).closest('.rt-table-picker')) close();
}
function onScroll(): void {
  close();
}

/** Opens the size picker under `anchor` (a button), or at the cursor. */
export function openTablePicker(view: EditorView, anchor?: DOMRect): void {
  close();
  let rows = 3;
  let cols = 3;
  const box = document.createElement('div');
  box.className = 'rt-menu rt-table-picker';
  box.tabIndex = 0;
  box.setAttribute('role', 'grid');
  box.setAttribute('aria-label', 'Table size');
  const grid = document.createElement('div');
  grid.className = 'rt-table-picker-grid';
  const label = document.createElement('div');
  label.className = 'rt-table-picker-label';
  const cells: HTMLElement[] = [];
  for (let r = 1; r <= MAX; r++) {
    for (let c = 1; c <= MAX; c++) {
      const cell = document.createElement('div');
      cell.className = 'rt-table-picker-cell';
      cell.addEventListener('mouseenter', () => show(r, c));
      cell.addEventListener('mousedown', (e) => {
        e.preventDefault();
        pick(r, c);
      });
      grid.appendChild(cell);
      cells.push(cell);
    }
  }
  const show = (r: number, c: number) => {
    rows = r;
    cols = c;
    cells.forEach((el, i) => el.classList.toggle('is-on', Math.floor(i / MAX) < r && i % MAX < c));
    label.textContent = `${r} × ${c} table`;
  };
  const pick = (r: number, c: number) => {
    close();
    insertTable(view, r, c);
    view.focus();
  };
  box.addEventListener('keydown', (e) => {
    const step: Record<string, [number, number]> = { ArrowDown: [1, 0], ArrowUp: [-1, 0], ArrowRight: [0, 1], ArrowLeft: [0, -1] };
    if (step[e.key]) show(Math.min(MAX, Math.max(2, rows + step[e.key][0])), Math.min(MAX, Math.max(1, cols + step[e.key][1])));
    else if (e.key === 'Enter') pick(rows, cols);
    else if (e.key === 'Escape') close(view);
    else return;
    e.preventDefault();
    e.stopPropagation();
  });
  box.append(grid, label);
  document.body.appendChild(box);
  show(rows, cols);

  const caret = view.coordsAtPos(view.state.selection.main.head);
  const x = anchor ? anchor.left : caret?.left ?? window.innerWidth / 2;
  const y = anchor ? anchor.bottom + 4 : (caret?.bottom ?? window.innerHeight / 3) + 6;
  const { width, height } = box.getBoundingClientRect();
  box.style.left = `${Math.max(8, Math.min(x, window.innerWidth - width - 8))}px`;
  box.style.top = `${Math.max(8, Math.min(y, window.innerHeight - height - 8))}px`;
  open = box;
  box.focus();
  setTimeout(() => {
    window.addEventListener('mousedown', onOutside, true);
    window.addEventListener('scroll', onScroll, true);
  });
}
