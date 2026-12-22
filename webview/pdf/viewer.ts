// RT4VSC PDF viewer webview. pdf.js renders pages lazily into canvases with a selectable text
// layer on top. The default zoom, "fit content width", finds where the ink is on a sample of
// pages and zooms so that block fills the pane, pushing the white margins off-screen.
// The extension host sends the file's bytes (so it works the same over Remote-SSH) and relays
// the editor title bar's buttons as {type: 'command'} messages.
import {
  AnnotationMode,
  getDocument,
  GlobalWorkerOptions,
  PasswordResponses,
  TextLayer,
  type PDFDocumentLoadingTask,
  type PDFDocumentProxy,
  type PDFPageProxy,
  type PageViewport,
} from 'pdfjs-dist';
import { bodyWords, itemsToLines } from './readtime';
import { buildPageText, findInPage, matchSpans, normalizeQuery, type Match, type PageText } from './find';
import {
  clampScale,
  combineBoxes,
  detectContentBox,
  fitContent,
  fitPage,
  fitWidth,
  normalizeBox,
  rotateBox,
  type NormBox,
} from './layout';

declare function acquireVsCodeApi(): {
  postMessage(msg: unknown): void;
  getState(): unknown;
  setState(state: unknown): void;
};

type Mode = 'content' | 'width' | 'page' | 'manual';

/** Where the reader was: restored after reloads and when the file is reopened. */
export interface Saved {
  /** Page at the top of the view (0-based) and how far down it (0..1) the view starts. */
  page: number;
  within: number;
  /** Horizontal centre of the view as a fraction of the page width (manual zoom only). */
  x: number;
  mode: Mode;
  scale: number;
  rotation: number;
}

type FromHost =
  | { type: 'load'; data: Uint8Array; restore?: Saved; reload?: boolean }
  | { type: 'command'; command: string; arg?: unknown }
  | { type: 'password'; password?: string };

const vscode = acquireVsCodeApi();
const GUTTER = 12;
const PAGE_GAP = 10;
const ZOOM_STEP = 1.2;
const SAMPLE_PAGES = 8;
const SAMPLE_WIDTH = 400;
const MAX_CANVASES = 14;
const MAX_CANVAS_PIXELS = 16_777_216;

const cfg = document.body.dataset;
const viewer = document.getElementById('viewer') as HTMLDivElement;
const pagesEl = document.getElementById('pages') as HTMLDivElement;
const messageEl = document.getElementById('message') as HTMLDivElement;
const findBar = document.getElementById('findbar') as HTMLDivElement;
const findInput = document.getElementById('find-input') as HTMLInputElement;
const findCount = document.getElementById('find-count') as HTMLSpanElement;

// ---- pdf.js worker -----------------------------------------------------------------------------
// The worker script is a webview resource on another origin than the webview document, and
// browsers only start workers from same-origin URLs, so it is fetched and started from a blob:.
let workerReady: Promise<void> | undefined;
function startWorker(): Promise<void> {
  workerReady ??= (async () => {
    const src = await (await fetch(cfg.worker!)).text();
    const url = URL.createObjectURL(new Blob([src], { type: 'text/javascript' }));
    GlobalWorkerOptions.workerPort = new Worker(url, { type: 'module' });
  })();
  return workerReady;
}

// ---- document state ----------------------------------------------------------------------------

interface PageView {
  index: number;
  el: HTMLDivElement;
  /** Size at scale 1 with the current rotation applied (CSS px). */
  w1: number;
  h1: number;
  /** The page's own /Rotate. */
  baseRotation: number;
  canvas?: HTMLCanvasElement;
  /** Scale × rotation the canvas was drawn at, e.g. "1.5@90". */
  drawn?: string;
  textLayer?: TextLayer;
  textDiv?: HTMLDivElement;
  textKey?: string;
  /** Set while the text layer is being built, so two callers don't build it twice. */
  textBuilding?: Promise<void>;
  linksKey?: string;
}

let doc: PDFDocumentProxy | undefined;
let loadingTask: PDFDocumentLoadingTask | undefined;
let pages: PageView[] = [];
let mode: Mode = 'content';
let scale = 1;
let rotation = 0;
/** Where the ink is, as fractions of an unrotated page; null if not (yet) known. */
let contentBox: NormBox | null = null;
let detecting: Promise<void> | undefined;
let generation = 0;
/** False until the first layout of a document; nothing renders before then (scale isn't known). */
let laidOut = false;
const near = new Set<number>();
const pageProxies = new Map<number, Promise<PDFPageProxy>>();
const textContents = new Map<number, ReturnType<PDFPageProxy['getTextContent']>>();
const pageTexts = new Map<number, Promise<PageText>>();
let passwordUpdate: ((password: string) => void) | undefined;

const post = (msg: unknown) => vscode.postMessage(msg);
// Anything that escapes is reported to the host (shown by the hidden rt4vsc.pdf.state command).
window.addEventListener('error', (e) => post({ type: 'error', message: String(e.message || e.error) }));
window.addEventListener('unhandledrejection', (e) => post({ type: 'error', message: String(e.reason?.stack ?? e.reason) }));
const getPage = (i: number) => {
  let p = pageProxies.get(i);
  if (!p) pageProxies.set(i, (p = doc!.getPage(i + 1)));
  return p;
};
const textContent = (i: number) => {
  let t = textContents.get(i);
  if (!t) textContents.set(i, (t = getPage(i).then((p) => p.getTextContent())));
  return t;
};
/** Each page's text as find sees it; resolved copies are kept for painting highlights. */
const resolvedTexts = new Map<number, PageText>();
const pageText = (i: number) => {
  let t = pageTexts.get(i);
  if (!t) {
    t = textContent(i).then((tc) => {
      const pt = buildPageText(tc.items.filter((it) => 'str' in it) as { str: string; hasEOL: boolean }[]);
      resolvedTexts.set(i, pt);
      return pt;
    });
    pageTexts.set(i, t);
  }
  return t;
};
const pageRotation = (pv: PageView) => (pv.baseRotation + rotation) % 360;
const viewportOf = (page: PDFPageProxy, pv: PageView, s: number): PageViewport =>
  page.getViewport({ scale: s, rotation: pageRotation(pv) });

function showMessage(text: string, error = false): void {
  messageEl.textContent = text;
  messageEl.classList.toggle('error', error);
  messageEl.hidden = !text;
}

// ---- loading -----------------------------------------------------------------------------------

async function load(data: Uint8Array, restore: Saved | undefined, reload: boolean): Promise<void> {
  const gen = ++generation;
  const keep = reload && pages.length ? snapshot() : undefined;
  if (!pages.length) showMessage('Loading…');
  try {
    await startWorker();
    post({ type: 'phase', phase: 'worker started' });
    await loadingTask?.destroy();
    loadingTask = getDocument({
      data,
      cMapUrl: cfg.cmaps,
      cMapPacked: true,
      standardFontDataUrl: cfg.fonts,
      wasmUrl: cfg.wasm,
      // Fetch cmaps/fonts/wasm on this thread: requests from the blob: worker would bypass the
      // webview's resource loader.
      useWorkerFetch: false,
      enableXfa: false,
    });
    loadingTask.onPassword = (update: (p: string) => void, reason: number) => {
      passwordUpdate = update;
      post({ type: 'needPassword', retry: reason === PasswordResponses.INCORRECT_PASSWORD });
    };
    const d = await loadingTask.promise;
    if (gen !== generation) return;
    doc = d;
    post({ type: 'phase', phase: `parsed ${d.numPages} pages` });
  } catch (e) {
    if (gen !== generation) return;
    const msg = e instanceof Error ? e.message : String(e);
    showMessage(`Couldn't open this PDF: ${msg}`, true);
    post({ type: 'error', message: msg });
    return;
  }

  pageProxies.clear();
  textContents.clear();
  pageTexts.clear();
  resolvedTexts.clear();
  contentBox = null;
  detecting = undefined;
  const saved = keep ?? restore;
  if (saved) {
    mode = saved.mode;
    scale = clampScale(saved.scale || 1);
    rotation = saved.rotation || 0;
  }
  await buildPages();
  if (gen !== generation) return;
  detecting = detectBox(gen);
  if (mode === 'content') await detecting;
  post({ type: 'phase', phase: 'laid out' });
  if (gen !== generation) return;
  showMessage('');
  layout(null);
  if (saved) restorePosition(saved);
  else viewer.scrollTop = 0;
  updateStatus();
  if (findQuery) void runFind(findInput.value, false);
  void countWords(gen);
}

/** Words per page for the host's read-time estimate, read in the background a page at a time
 * (the text is cached and shared with find and the text layer). */
async function countWords(gen: number): Promise<void> {
  const lines: string[][] = [];
  for (let i = 0; i < pages.length; i++) {
    try {
      lines.push(itemsToLines((await textContent(i)).items as { str?: string; hasEOL?: boolean }[]));
    } catch {
      lines.push([]);
    }
    if (gen !== generation) return;
    await new Promise((r) => setTimeout(r, 0)); // let scrolling and rendering in between
  }
  if (gen !== generation) return;
  post({ type: 'words', ...bodyWords(lines) });
}

/** Placeholders for every page, sized from each page's viewport so scrolling is stable. */
async function buildPages(): Promise<void> {
  laidOut = false;
  observer.disconnect();
  near.clear();
  pagesEl.textContent = '';
  pages = [];
  const n = doc!.numPages;
  // Sizes: fetch every page's viewport (cheap: no rendering), in parallel batches.
  const proxies = await Promise.all(Array.from({ length: n }, (_, i) => getPage(i)));
  for (let i = 0; i < n; i++) {
    const p = proxies[i];
    const el = document.createElement('div');
    el.className = 'page';
    el.dataset.page = String(i + 1);
    const pv: PageView = { index: i, el, w1: 0, h1: 0, baseRotation: p.rotate };
    const vp = viewportOf(p, pv, 1);
    pv.w1 = vp.width;
    pv.h1 = vp.height;
    pagesEl.append(el);
    pages.push(pv);
    observer.observe(el);
  }
}

/** Renders a few pages small and finds the block their ink sits in. */
async function detectBox(gen: number): Promise<void> {
  const n = doc!.numPages;
  const count = Math.min(n, SAMPLE_PAGES);
  const sample = [...new Set(Array.from({ length: count }, (_, k) => (count === 1 ? 0 : Math.round((k * (n - 1)) / (count - 1)))))];
  const boxes: NormBox[] = [];
  const canvas = document.createElement('canvas');
  const ctx = canvas.getContext('2d', { willReadFrequently: true })!;
  for (const i of sample) {
    if (gen !== generation) return;
    try {
      const page = await getPage(i);
      const base = page.getViewport({ scale: 1 });
      const vp = page.getViewport({ scale: SAMPLE_WIDTH / base.width });
      canvas.width = Math.max(1, Math.round(vp.width));
      canvas.height = Math.max(1, Math.round(vp.height));
      // intent 'print' renders without yielding to requestAnimationFrame, so detection finishes
      // (and the first layout happens) even while the webview is hidden.
      await page.render({ canvas, canvasContext: ctx, viewport: vp, intent: 'print', annotationMode: AnnotationMode.DISABLE }).promise;
      const img = ctx.getImageData(0, 0, canvas.width, canvas.height);
      const box = detectContentBox(img.data, img.width, img.height);
      if (box) boxes.push(normalizeBox(box, img.width, img.height));
    } catch (e) {
      console.warn('[pdf] content detection failed on page', i + 1, e);
    }
  }
  if (gen !== generation) return;
  contentBox = combineBoxes(boxes);
  if (mode === 'content' && laidOut) layout();
}

// ---- layout ------------------------------------------------------------------------------------

/** Horizontal centre of the content box on a page, as a fraction of its (rotated) width. */
const contentCentre = (): number => {
  const b = contentBox ? rotateBox(contentBox, rotation) : undefined;
  return b ? (b.left + b.right) / 2 : 0.5;
};

/** The page whose size the fit modes fit: the median width, so an odd landscape page doesn't. */
function referencePage(): PageView {
  const sorted = [...pages].sort((a, b) => a.w1 - b.w1);
  return sorted[sorted.length >> 1];
}

/** Computes the scale for fit modes and positions every page. */
function layout(anchor?: Anchor | null): void {
  if (!pages.length) return;
  const a = anchor === null ? undefined : anchor ?? anchorAt(0, viewer.clientWidth / 2);
  const paneW = viewer.clientWidth;
  const paneH = viewer.clientHeight;
  const ref = referencePage();
  const box = contentBox ? rotateBox(contentBox, rotation) : null;
  if (mode === 'content' && box) scale = fitContent(box, ref.w1, paneW, GUTTER).scale;
  else if (mode === 'content' || mode === 'width') scale = fitWidth(ref.w1, paneW, GUTTER);
  else if (mode === 'page') scale = fitPage(ref.w1, ref.h1, paneW, paneH, GUTTER);

  const clip = mode === 'content' && !!box;
  viewer.classList.toggle('clip-x', clip);
  const widest = Math.max(...pages.map((p) => p.w1)) * scale;
  const centre = contentCentre();
  pagesEl.style.width = clip ? `${paneW}px` : `${Math.max(paneW, widest + 2 * GUTTER)}px`;
  for (const pv of pages) {
    const w = pv.w1 * scale;
    const h = pv.h1 * scale;
    const left = clip ? paneW / 2 - centre * w : widest + 2 * GUTTER <= paneW ? (paneW - w) / 2 : GUTTER + (widest - w) / 2;
    const s = pv.el.style;
    s.width = `${w}px`;
    s.height = `${h}px`;
    s.marginLeft = `${left}px`;
    s.setProperty('--scale-factor', String(scale));
    s.setProperty('--total-scale-factor', String(scale));
  }
  laidOut = true;
  if (a) restoreAnchor(a);
  if (clip) viewer.scrollLeft = 0;
  updateStatus();
  scheduleRender(120);
}

interface Anchor {
  page: number;
  /** Fraction down/across the page of the anchored point. */
  fy: number;
  fx: number;
  /** Where in the pane (px from its top-left) the point is. */
  dy: number;
  dx: number;
}

/** The document point at (dx, dy) in the pane. */
function anchorAt(dy: number, dx: number): Anchor | undefined {
  if (!pages.length) return undefined;
  const y = viewer.scrollTop + dy;
  const x = viewer.scrollLeft + dx;
  let lo = 0;
  let hi = pages.length - 1;
  while (lo < hi) {
    const mid = (lo + hi + 1) >> 1;
    // The gap above a page counts as that page, so "top of page 7" anchors to page 7.
    if (pages[mid].el.offsetTop - PAGE_GAP <= y) lo = mid;
    else hi = mid - 1;
  }
  const el = pages[lo].el;
  return {
    page: lo,
    fy: (y - el.offsetTop) / (el.offsetHeight || 1),
    fx: (x - el.offsetLeft) / (el.offsetWidth || 1),
    dy,
    dx,
  };
}

function restoreAnchor(a: Anchor): void {
  const el = pages[Math.min(a.page, pages.length - 1)].el;
  viewer.scrollTop = el.offsetTop + a.fy * el.offsetHeight - a.dy;
  if (!viewer.classList.contains('clip-x')) viewer.scrollLeft = el.offsetLeft + a.fx * el.offsetWidth - a.dx;
}

function snapshot(): Saved {
  const a = anchorAt(0, viewer.clientWidth / 2);
  return { page: a?.page ?? 0, within: a?.fy ?? 0, x: a?.fx ?? 0.5, mode, scale, rotation };
}

function restorePosition(s: Saved): void {
  const page = Math.min(Math.max(0, s.page | 0), pages.length - 1);
  restoreAnchor({ page, fy: s.within || 0, fx: s.x ?? 0.5, dy: 0, dx: viewer.clientWidth / 2 });
}

function setMode(m: Mode, newScale?: number, anchor?: Anchor): void {
  mode = m;
  if (newScale !== undefined) scale = clampScale(newScale);
  const a = anchor ?? anchorAt(viewer.clientHeight / 2, viewer.clientWidth / 2);
  if (m === 'content' && !contentBox && detecting) void detecting.then(() => mode === 'content' && layout());
  layout(a);
  saveSoon();
}

function zoomBy(factor: number, anchor?: Anchor): void {
  setMode('manual', scale * factor, anchor);
}

// ---- rendering ---------------------------------------------------------------------------------

const observer = new IntersectionObserver(
  (entries) => {
    for (const e of entries) {
      const i = Number((e.target as HTMLElement).dataset.page) - 1;
      if (e.isIntersecting) near.add(i);
      else near.delete(i);
    }
    scheduleRender(0);
  },
  { root: viewer, rootMargin: '100% 0px' },
);

let renderTimer: ReturnType<typeof setTimeout> | undefined;
let rendering = false;
function scheduleRender(delay: number): void {
  clearTimeout(renderTimer);
  renderTimer = setTimeout(pump, delay);
}

const drawKey = () => `${scale.toFixed(4)}@${rotation}@${devicePixelRatio}`;

/** Renders the nearest page that's out of date, then comes back for the next. */
async function pump(): Promise<void> {
  if (rendering || !doc || !laidOut) return;
  const key = drawKey();
  const mid = viewer.scrollTop + viewer.clientHeight / 2;
  const todo = [...near]
    .map((i) => pages[i])
    .filter((pv) => pv && (pv.drawn !== key || pv.textKey !== `${rotation}`))
    .sort((a, b) => Math.abs(a.el.offsetTop + a.el.offsetHeight / 2 - mid) - Math.abs(b.el.offsetTop + b.el.offsetHeight / 2 - mid));
  const pv = todo[0];
  if (!pv) return;
  rendering = true;
  const gen = generation;
  try {
    if (pv.drawn !== key) await drawPage(pv, key);
    if (gen === generation) await ensureTextLayer(pv);
  } catch (e) {
    if ((e as { name?: string })?.name !== 'RenderingCancelledException') console.warn('[pdf] render failed', pv.index + 1, e);
    pv.drawn = key; // don't spin on a page that can't render
  } finally {
    rendering = false;
  }
  if (gen === generation) {
    releaseFarCanvases();
    scheduleRender(0);
  }
}

async function drawPage(pv: PageView, key: string): Promise<void> {
  const page = await getPage(pv.index);
  const vp = viewportOf(page, pv, scale);
  let out = devicePixelRatio || 1;
  if (vp.width * vp.height * out * out > MAX_CANVAS_PIXELS) out = Math.sqrt(MAX_CANVAS_PIXELS / (vp.width * vp.height));
  const canvas = document.createElement('canvas');
  canvas.width = Math.max(1, Math.floor(vp.width * out));
  canvas.height = Math.max(1, Math.floor(vp.height * out));
  canvas.className = 'page-canvas';
  await page.render({ canvas, viewport: vp, transform: out !== 1 ? [out, 0, 0, out, 0, 0] : undefined }).promise;
  pv.canvas?.remove();
  pv.canvas = canvas;
  pv.drawn = key;
  pv.el.prepend(canvas);
  if (pv.linksKey !== `${rotation}`) void buildLinks(pv, page);
}

/** Creates (or rescales) the selectable text layer for a page. */
async function ensureTextLayer(pv: PageView): Promise<void> {
  while (pv.textBuilding) await pv.textBuilding;
  const p = buildTextLayer(pv);
  pv.textBuilding = p;
  try {
    await p;
  } finally {
    if (pv.textBuilding === p) pv.textBuilding = undefined;
  }
}

async function buildTextLayer(pv: PageView): Promise<void> {
  const page = await getPage(pv.index);
  const vp = viewportOf(page, pv, scale);
  if (pv.textLayer && pv.textKey === `${rotation}`) {
    pv.textLayer.update({ viewport: vp });
    return;
  }
  pv.textLayer?.cancel();
  pv.textDiv?.remove();
  const div = document.createElement('div');
  div.className = 'textLayer';
  pv.el.append(div);
  const tl = new TextLayer({ textContentSource: await textContent(pv.index), container: div, viewport: vp });
  pv.textLayer = tl;
  pv.textDiv = div;
  pv.textKey = `${rotation}`;
  await tl.render();
  paintHighlights();
}

/** Clickable link annotations: URLs go to the host, internal links scroll to their target. */
async function buildLinks(pv: PageView, page: PDFPageProxy): Promise<void> {
  pv.linksKey = `${rotation}`;
  pv.el.querySelector('.linkLayer')?.remove();
  const annots = (await page.getAnnotations({ intent: 'display' })) as {
    subtype: string;
    rect: number[];
    url?: string;
    unsafeUrl?: string;
    dest?: unknown;
  }[];
  const links = annots.filter((a) => a.subtype === 'Link' && (a.url || a.unsafeUrl || a.dest));
  if (!links.length) return;
  const vp = viewportOf(page, pv, 1);
  const layer = document.createElement('div');
  layer.className = 'linkLayer';
  for (const l of links) {
    const [x1, y1] = vp.convertToViewportPoint(l.rect[0], l.rect[1]);
    const [x2, y2] = vp.convertToViewportPoint(l.rect[2], l.rect[3]);
    const a = document.createElement('a');
    a.style.left = `${(100 * Math.min(x1, x2)) / vp.width}%`;
    a.style.top = `${(100 * Math.min(y1, y2)) / vp.height}%`;
    a.style.width = `${(100 * Math.abs(x2 - x1)) / vp.width}%`;
    a.style.height = `${(100 * Math.abs(y2 - y1)) / vp.height}%`;
    const url = l.url ?? l.unsafeUrl;
    if (url) {
      a.href = url;
      a.title = url;
    } else a.href = '#';
    a.addEventListener('click', (ev) => {
      ev.preventDefault();
      if (url) post({ type: 'openExternal', url });
      else void goToDest(l.dest);
    });
    layer.append(a);
  }
  pv.el.append(layer);
}

async function goToDest(dest: unknown): Promise<void> {
  if (!doc) return;
  const explicit = typeof dest === 'string' ? await doc.getDestination(dest) : (dest as unknown[] | null);
  if (!Array.isArray(explicit)) return;
  const ref = explicit[0];
  const index = typeof ref === 'number' ? ref : await doc.getPageIndex(ref as { num: number; gen: number });
  const pv = pages[index];
  if (!pv) return;
  let fy = 0;
  const kind = (explicit[1] as { name?: string })?.name;
  const top = kind === 'XYZ' ? (explicit[3] as number | null) : kind === 'FitH' || kind === 'FitBH' ? (explicit[2] as number | null) : null;
  if (typeof top === 'number') {
    const left = kind === 'XYZ' && typeof explicit[2] === 'number' ? explicit[2] : 0;
    const [, y] = viewportOf(await getPage(index), pv, 1).convertToViewportPoint(left, top);
    fy = Math.min(1, Math.max(0, y / pv.h1));
  }
  viewer.scrollTop = pv.el.offsetTop + fy * pv.el.offsetHeight - 8;
}

/** Frees the canvases of pages far from the view once too many are held. */
function releaseFarCanvases(): void {
  const drawn = pages.filter((p) => p.canvas && !near.has(p.index));
  const held = pages.filter((p) => p.canvas).length;
  if (held <= MAX_CANVASES) return;
  const mid = viewer.scrollTop + viewer.clientHeight / 2;
  drawn.sort((a, b) => Math.abs(b.el.offsetTop - mid) - Math.abs(a.el.offsetTop - mid));
  for (const p of drawn.slice(0, held - MAX_CANVASES)) {
    p.canvas!.width = p.canvas!.height = 0;
    p.canvas!.remove();
    p.canvas = undefined;
    p.drawn = undefined;
  }
}

// ---- navigation & status -----------------------------------------------------------------------

/** The page most of the top third of the view is on. */
function currentPage(): number {
  return anchorAt(viewer.clientHeight / 3, 0)?.page ?? 0;
}

function goToPage(i: number): void {
  const pv = pages[Math.min(Math.max(0, i), pages.length - 1)];
  if (pv) viewer.scrollTop = pv.el.offsetTop - PAGE_GAP / 2;
}

function stepPage(delta: number): void {
  if (!pages.length) return;
  const cur = currentPage();
  // "Previous" from part-way down a page goes to that page's top first.
  if (delta < 0 && viewer.scrollTop > pages[cur].el.offsetTop + 4) return goToPage(cur);
  goToPage(cur + delta);
}

let lastState = '';
function updateStatus(): void {
  if (!pages.length) return;
  const page = currentPage();
  const state = {
    type: 'state',
    page: page + 1,
    pages: pages.length,
    scale,
    mode,
    rotation,
    contentBox,
    find: { query: findQuery, total: matches.length, current: current + 1 },
    saved: snapshot(),
  };
  const s = JSON.stringify(state);
  if (s === lastState) return;
  lastState = s;
  pendingState = state;
  stateTimer ??= setTimeout(() => {
    stateTimer = undefined;
    post(pendingState);
  }, 150);
}
let pendingState: unknown;
let stateTimer: ReturnType<typeof setTimeout> | undefined;

let saveTimer: ReturnType<typeof setTimeout> | undefined;
function saveSoon(): void {
  clearTimeout(saveTimer);
  saveTimer = setTimeout(() => {
    if (!pages.length) return;
    vscode.setState({ saved: snapshot() });
    updateStatus();
  }, 250);
}

// A timer rather than requestAnimationFrame: rAF stops while the window is occluded, and the
// host should still learn where the view is.
// Programmatic scrolls call it directly too: scroll events are only dispatched when the page
// renders, which a hidden webview doesn't.
let scrollTimer: ReturnType<typeof setTimeout> | undefined;
function scheduleStatus(): void {
  scrollTimer ??= setTimeout(() => {
    scrollTimer = undefined;
    updateStatus();
    saveSoon();
  }, 50);
}
viewer.addEventListener('scroll', scheduleStatus);

let resizeTimer: ReturnType<typeof setTimeout> | undefined;
let lastSize = '';
new ResizeObserver(() => {
  const size = `${viewer.clientWidth}x${viewer.clientHeight}`;
  if (size === lastSize) return;
  lastSize = size;
  clearTimeout(resizeTimer);
  resizeTimer = setTimeout(() => laidOut && layout(), 80);
}).observe(viewer);

// Pinch / Ctrl+wheel zooms around the pointer.
viewer.addEventListener(
  'wheel',
  (e) => {
    if (!e.ctrlKey && !e.metaKey) return;
    e.preventDefault();
    const r = viewer.getBoundingClientRect();
    const factor = Math.exp(-e.deltaY * (e.deltaMode === 1 ? 0.05 : 0.0025));
    zoomBy(factor, anchorAt(e.clientY - r.top, e.clientX - r.left));
  },
  { passive: false },
);

document.addEventListener('keydown', (e) => {
  const mod = e.metaKey || e.ctrlKey;
  const inField = e.target instanceof HTMLInputElement;
  if (mod && e.key.toLowerCase() === 'f') {
    e.preventDefault();
    openFind();
  } else if (e.key === 'Escape' && !findBar.hidden) {
    closeFind();
  } else if (!inField && !mod && (e.key === 'PageDown' || e.key === 'PageUp')) {
    e.preventDefault();
    stepPage(e.key === 'PageDown' ? 1 : -1);
  }
});

// ---- find --------------------------------------------------------------------------------------

let findQuery = '';
let matches: Match[] = [];
let current = -1;
let findGen = 0;

function openFind(): void {
  findBar.hidden = false;
  const sel = window.getSelection()?.toString().trim();
  if (sel && sel.length < 200 && !sel.includes('\n')) {
    findInput.value = sel;
    void runFind(sel, true);
  }
  findInput.focus();
  findInput.select();
}

function closeFind(): void {
  findBar.hidden = true;
  findGen++;
  findQuery = '';
  matches = [];
  current = -1;
  paintHighlights();
  updateFindCount();
  viewer.focus();
}

function updateFindCount(): void {
  findCount.textContent = !findQuery ? '' : matches.length ? `${current + 1} of ${matches.length}` : 'No results';
  findBar.classList.toggle('no-results', !!findQuery && !matches.length);
  updateStatus();
}

/** Searches every page in order; jumps to the first match at or after the current page. */
async function runFind(raw: string, jump: boolean): Promise<void> {
  const gen = ++findGen;
  findQuery = normalizeQuery(raw);
  matches = [];
  current = -1;
  paintHighlights();
  updateFindCount();
  if (!findQuery || !doc) return;
  const from = currentPage();
  for (let i = 0; i < pages.length; i++) {
    const found = findInPage(await pageText(i), findQuery, i);
    if (gen !== findGen) return;
    matches.push(...found);
    if (current < 0 && found.length && i >= from) {
      current = matches.length - found.length;
      if (jump) void revealMatch();
    }
    if (found.length || i === pages.length - 1) updateFindCount();
  }
  if (current < 0 && matches.length) {
    current = 0;
    if (jump) void revealMatch();
  }
  paintHighlights();
  updateFindCount();
}

function stepMatch(delta: number): void {
  if (findBar.hidden) openFind();
  if (!matches.length) return;
  current = (current + delta + matches.length) % matches.length;
  updateFindCount();
  void revealMatch();
}

function matchRanges(m: Match, pt: PageText): Range[] {
  const pv = pages[m.page];
  const divs = pv?.textLayer?.textDivs;
  if (!divs) return [];
  const out: Range[] = [];
  for (const s of matchSpans(pt, m)) {
    const node = divs[s.item]?.firstChild;
    if (!node || node.nodeType !== Node.TEXT_NODE) continue;
    const len = (node as Text).length;
    const r = document.createRange();
    r.setStart(node, Math.min(s.from, len));
    r.setEnd(node, Math.min(s.to, len));
    out.push(r);
  }
  return out;
}

/** Find highlights use the CSS Custom Highlight API, so the text layer's DOM is untouched. */
function paintHighlights(): void {
  const css = CSS as unknown as { highlights?: Map<string, unknown> };
  const H = (window as unknown as { Highlight?: new (...r: Range[]) => unknown }).Highlight;
  if (!css.highlights || !H) return;
  const all: Range[] = [];
  const cur: Range[] = [];
  matches.forEach((m, k) => {
    const pt = resolvedTexts.get(m.page);
    if (!pt) return;
    const rs = matchRanges(m, pt);
    (k === current ? cur : all).push(...rs);
  });
  css.highlights.set('rt-find', new H(...all));
  css.highlights.set('rt-find-current', new H(...cur));
}

async function revealMatch(): Promise<void> {
  const m = matches[current];
  if (!m) return;
  const pv = pages[m.page];
  // Bring the page in first so its text layer can be built, then centre on the match.
  const visible = pv.el.offsetTop < viewer.scrollTop + viewer.clientHeight && pv.el.offsetTop + pv.el.offsetHeight > viewer.scrollTop;
  if (!visible) viewer.scrollTop = pv.el.offsetTop;
  await ensureTextLayer(pv);
  if (matches[current] !== m) return;
  paintHighlights();
  const r = matchRanges(m, resolvedTexts.get(m.page)!)[0];
  if (!r) return;
  const rect = r.getBoundingClientRect();
  const pane = viewer.getBoundingClientRect();
  if (rect.top < pane.top + 40 || rect.bottom > pane.bottom - 40) viewer.scrollTop += rect.top - pane.top - viewer.clientHeight / 3;
  if (!viewer.classList.contains('clip-x') && (rect.left < pane.left || rect.right > pane.right)) {
    viewer.scrollLeft += rect.left - pane.left - viewer.clientWidth / 2;
  }
}

let findTimer: ReturnType<typeof setTimeout> | undefined;
findInput.addEventListener('input', () => {
  clearTimeout(findTimer);
  findTimer = setTimeout(() => void runFind(findInput.value, true), 150);
});
findInput.addEventListener('keydown', (e) => {
  if (e.key === 'Enter') {
    e.preventDefault();
    if (normalizeQuery(findInput.value) !== findQuery) void runFind(findInput.value, true);
    else stepMatch(e.shiftKey ? -1 : 1);
  }
});
document.getElementById('find-prev')!.addEventListener('click', () => stepMatch(-1));
document.getElementById('find-next')!.addEventListener('click', () => stepMatch(1));
document.getElementById('find-close')!.addEventListener('click', () => closeFind());

// ---- messages ----------------------------------------------------------------------------------

function command(name: string, arg?: unknown): void {
  runCommand(name, arg);
  scheduleStatus();
}

function runCommand(name: string, arg?: unknown): void {
  const mid = () => anchorAt(viewer.clientHeight / 2, viewer.clientWidth / 2);
  switch (name) {
    case 'zoomIn':
      return zoomBy(ZOOM_STEP, mid());
    case 'zoomOut':
      return zoomBy(1 / ZOOM_STEP, mid());
    case 'zoomReset':
      return setMode('manual', 96 / 72);
    case 'fitContent':
      return setMode('content');
    case 'fitWidth':
      return setMode('width');
    case 'fitPage':
      return setMode('page');
    case 'prevPage':
      return stepPage(-1);
    case 'nextPage':
      return stepPage(1);
    case 'firstPage':
      return goToPage(0);
    case 'lastPage':
      return goToPage(pages.length - 1);
    case 'goToPage':
      return goToPage(Number(arg) - 1);
    case 'find':
      return openFind();
    case 'findNext':
      return stepMatch(1);
    case 'findPrev':
      return stepMatch(-1);
    case 'rotateCw':
    case 'rotateCcw': {
      const a = anchorAt(0, viewer.clientWidth / 2);
      rotation = (rotation + (name === 'rotateCw' ? 90 : 270)) % 360;
      for (const pv of pages) [pv.w1, pv.h1] = [pv.h1, pv.w1];
      for (const pv of pages) pv.linksKey = undefined;
      layout(a ? { ...a, fy: 0, dy: 0 } : undefined);
      saveSoon();
      return;
    }
  }
}

window.addEventListener('message', (e: MessageEvent<FromHost>) => {
  const m = e.data;
  if (m.type === 'load') {
    const st = vscode.getState() as { saved?: Saved } | undefined;
    void load(m.data, m.reload ? undefined : st?.saved ?? m.restore, !!m.reload);
  } else if (m.type === 'command') command(m.command, m.arg);
  else if (m.type === 'password') {
    if (m.password !== undefined) passwordUpdate?.(m.password);
    else showMessage('This PDF is password protected.', true);
  }
});

// For poking at from devtools ("Developer: Open Webview Developer Tools").
Object.assign(globalThis, { __rtPdf: () => ({ pages: pages.length, scale, mode, rotation, contentBox, matches, current }) });
post({ type: 'ready' });
