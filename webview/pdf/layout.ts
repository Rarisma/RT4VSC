// Pure layout maths for the PDF viewer: finding where the ink is on a rendered page, combining
// that over several pages, and turning it into a zoom + horizontal offset. No DOM, so it runs
// under node --test (see test/layout.test.ts).

/** A rectangle in pixels of the image it was found in. right/bottom are exclusive. */
export interface Box {
  left: number;
  right: number;
  top: number;
  bottom: number;
}

/** A rectangle as fractions (0..1) of the page's width and height. */
export type NormBox = Box;

export interface DetectOptions {
  /** How far (0..255, per channel) a pixel must be from the background to count as ink. */
  tolerance?: number;
  /**
   * Fraction of the page's ink allowed to fall outside the box on each side. Keeps specks, scanner
   * dust and stray hairlines from stretching the box; a real column of text is far above it.
   */
  trim?: number;
}

/**
 * Finds the bounding box of the non-background pixels in an RGBA image. The background is the
 * median colour of the image's border (white for nearly every paper), and transparent pixels count
 * as white. Near-background pixels (light grey noise, faint watermarks) are ignored, and a small
 * share of the ink on each side is trimmed off so isolated specks don't widen the box.
 * Returns null for a blank page.
 */
export function detectContentBox(
  data: Uint8ClampedArray,
  width: number,
  height: number,
  opts: DetectOptions = {},
): Box | null {
  if (width <= 0 || height <= 0 || data.length < width * height * 4) return null;
  const tolerance = opts.tolerance ?? 48;
  const trim = opts.trim ?? 0.0005;

  // Composite onto white, so a transparent canvas reads as paper.
  const px = (i: number, c: number): number => {
    const a = data[i + 3];
    return a === 255 ? data[i + c] : Math.round((data[i + c] * a) / 255 + 255 - a);
  };

  // Background: per-channel median of the border pixels.
  const border: number[][] = [[], [], []];
  const addBorder = (x: number, y: number) => {
    const i = (y * width + x) * 4;
    for (let c = 0; c < 3; c++) border[c].push(px(i, c));
  };
  for (let x = 0; x < width; x++) {
    addBorder(x, 0);
    addBorder(x, height - 1);
  }
  for (let y = 1; y < height - 1; y++) {
    addBorder(0, y);
    addBorder(width - 1, y);
  }
  const bg = border.map((v) => {
    v.sort((a, b) => a - b);
    return v[v.length >> 1];
  });

  const cols = new Uint32Array(width);
  const rows = new Uint32Array(height);
  let total = 0;
  for (let y = 0; y < height; y++) {
    let i = y * width * 4;
    for (let x = 0; x < width; x++, i += 4) {
      const d = Math.max(Math.abs(px(i, 0) - bg[0]), Math.abs(px(i, 1) - bg[1]), Math.abs(px(i, 2) - bg[2]));
      if (d > tolerance) {
        cols[x]++;
        rows[y]++;
        total++;
      }
    }
  }
  if (total === 0) return null;

  const limit = Math.max(1, Math.floor(total * trim));
  const [left, right] = trimmedExtent(cols, limit);
  const [top, bottom] = trimmedExtent(rows, limit);
  return { left, right, top, bottom };
}

/** First and one-past-last index once `limit` ink pixels have been passed from each end. */
function trimmedExtent(counts: Uint32Array, limit: number): [number, number] {
  let lo = 0;
  for (let sum = 0; lo < counts.length; lo++) {
    sum += counts[lo];
    if (sum >= limit) break;
  }
  let hi = counts.length - 1;
  for (let sum = 0; hi > 0; hi--) {
    sum += counts[hi];
    if (sum >= limit) break;
  }
  // A page whose ink is all below the limit on one side still gets a sensible box.
  if (hi < lo) [lo, hi] = [hi, lo];
  return [lo, hi + 1];
}

/** A pixel box as fractions of the image it came from. */
export function normalizeBox(box: Box, width: number, height: number): NormBox {
  return { left: box.left / width, right: box.right / width, top: box.top / height, bottom: box.bottom / height };
}

/**
 * One box for the whole document from the boxes of several sample pages. Each side is taken
 * from near the generous end of the samples, but always skipping the single most extreme page
 * when there are three or more: that drops one-off outliers (the arXiv stamp down page 1's
 * margin, a full-bleed title page) while still widening for figures that stick out on a quarter
 * or more of the pages.
 */
export function combineBoxes(boxes: (NormBox | null | undefined)[]): NormBox | null {
  const found = boxes.filter((b): b is NormBox => !!b && b.right > b.left && b.bottom > b.top);
  const n = found.length;
  if (n === 0) return null;
  const skip = n >= 3 ? Math.max(1, Math.floor((n - 1) / 4)) : 0;
  const asc = (k: keyof Box) => found.map((b) => b[k]).sort((a, b) => a - b);
  return {
    left: asc('left')[skip],
    top: asc('top')[skip],
    right: asc('right')[n - 1 - skip],
    bottom: asc('bottom')[n - 1 - skip],
  };
}

/** The same box after the page is rotated clockwise by `rotation` degrees (0, 90, 180, 270). */
export function rotateBox(b: NormBox, rotation: number): NormBox {
  switch (((rotation % 360) + 360) % 360) {
    case 90:
      return { left: 1 - b.bottom, right: 1 - b.top, top: b.left, bottom: b.right };
    case 180:
      return { left: 1 - b.right, right: 1 - b.left, top: 1 - b.bottom, bottom: 1 - b.top };
    case 270:
      return { left: b.top, right: b.bottom, top: 1 - b.right, bottom: 1 - b.left };
    default:
      return { ...b };
  }
}

export const MIN_SCALE = 0.1;
export const MAX_SCALE = 10;
export const clampScale = (s: number): number => Math.min(MAX_SCALE, Math.max(MIN_SCALE, s));

/**
 * Fit-content-width: the zoom that makes the box's width fill the pane minus `gutter` on each
 * side, and the page's left edge (relative to the pane) that centres the box. `pageWidth` is the
 * page's width at scale 1. The offset is negative when the margins overflow off-screen.
 */
export function fitContent(
  box: NormBox,
  pageWidth: number,
  paneWidth: number,
  gutter: number,
): { scale: number; offset: number } {
  const contentWidth = Math.max(box.right - box.left, 0.05) * pageWidth;
  const scale = clampScale(Math.max(paneWidth - 2 * gutter, 50) / contentWidth);
  const offset = paneWidth / 2 - ((box.left + box.right) / 2) * pageWidth * scale;
  return { scale, offset };
}

/** Fit-page: the whole page (width and height) visible, with `gutter` around it. */
export function fitPage(pageWidth: number, pageHeight: number, paneWidth: number, paneHeight: number, gutter: number): number {
  return clampScale(Math.min((paneWidth - 2 * gutter) / pageWidth, (paneHeight - 2 * gutter) / pageHeight));
}

/** Fit-width: the whole page width, margins included. */
export function fitWidth(pageWidth: number, paneWidth: number, gutter: number): number {
  return clampScale((paneWidth - 2 * gutter) / pageWidth);
}
