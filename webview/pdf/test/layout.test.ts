import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { combineBoxes, detectContentBox, fitContent, fitPage, normalizeBox, rotateBox } from '../layout';

/** A white RGBA page with rectangles painted in the given grey level. */
function page(w: number, h: number, rects: [number, number, number, number, number?][]): Uint8ClampedArray {
  const d = new Uint8ClampedArray(w * h * 4).fill(255);
  for (const [x0, y0, x1, y1, v = 0] of rects) {
    for (let y = y0; y < y1; y++)
      for (let x = x0; x < x1; x++) {
        const i = (y * w + x) * 4;
        d[i] = d[i + 1] = d[i + 2] = v;
      }
  }
  return d;
}

test('detectContentBox: finds a text block inside white margins', () => {
  const d = page(200, 300, [[40, 30, 160, 270]]);
  assert.deepEqual(detectContentBox(d, 200, 300), { left: 40, right: 160, top: 30, bottom: 270 });
});

test('detectContentBox: blank page is null', () => {
  assert.equal(detectContentBox(page(50, 50, []), 50, 50), null);
});

test('detectContentBox: near-white and light grey noise is ignored', () => {
  const d = page(200, 300, [
    [40, 30, 160, 270],
    [2, 2, 30, 298, 240], // near-white smudge down the left margin
    [170, 10, 198, 290, 215], // light grey band in the right margin
  ]);
  assert.deepEqual(detectContentBox(d, 200, 300), { left: 40, right: 160, top: 30, bottom: 270 });
});

test('detectContentBox: an isolated speck in the margin does not widen the box', () => {
  const d = page(200, 300, [
    [40, 30, 160, 270],
    [5, 150, 7, 152], // 4-pixel speck
    [195, 10, 196, 11],
  ]);
  assert.deepEqual(detectContentBox(d, 200, 300), { left: 40, right: 160, top: 30, bottom: 270 });
});

test('detectContentBox: a thin page number below the text keeps the text width', () => {
  const d = page(200, 300, [
    [40, 30, 160, 250],
    [96, 280, 104, 288], // page number, centred
  ]);
  const b = detectContentBox(d, 200, 300)!;
  assert.equal(b.left, 40);
  assert.equal(b.right, 160);
});

test('detectContentBox: transparent pixels count as white paper', () => {
  const d = page(20, 20, [[5, 5, 15, 15]]);
  for (let i = 0; i < d.length; i += 4) if (d[i] === 255) d[i + 3] = 0;
  assert.deepEqual(detectContentBox(d, 20, 20), { left: 5, right: 15, top: 5, bottom: 15 });
});

test('detectContentBox: non-white background is taken from the border', () => {
  const d = page(100, 100, [
    [0, 0, 100, 100, 30], // dark slide
    [20, 20, 80, 80, 230], // light content
  ]);
  assert.deepEqual(detectContentBox(d, 100, 100), { left: 20, right: 80, top: 20, bottom: 80 });
});

test('combineBoxes: drops a one-page outlier (arXiv stamp on page 1)', () => {
  const body = { left: 0.15, right: 0.85, top: 0.1, bottom: 0.9 };
  const first = { left: 0.03, right: 0.85, top: 0.08, bottom: 0.9 };
  const c = combineBoxes([first, body, body, { ...body, right: 0.86 }, body])!;
  assert.equal(c.left, 0.15);
  assert.equal(c.right, 0.85);
});

test('combineBoxes: widens for figures that stick out on many pages', () => {
  const body = { left: 0.15, right: 0.85, top: 0.1, bottom: 0.9 };
  const wide = { left: 0.08, right: 0.92, top: 0.1, bottom: 0.9 };
  const c = combineBoxes([body, wide, body, wide, body, wide, body, wide])!;
  assert.equal(c.left, 0.08);
  assert.equal(c.right, 0.92);
});

test('combineBoxes: ignores blank pages, null when nothing found', () => {
  assert.equal(combineBoxes([null, null]), null);
  const b = { left: 0.2, right: 0.8, top: 0.1, bottom: 0.9 };
  assert.deepEqual(combineBoxes([null, b]), b);
});

test('rotateBox: 90/180/270 map the box with the page', () => {
  const b = { left: 0.1, right: 0.7, top: 0.2, bottom: 0.6 };
  assert.deepEqual(rotateBox(b, 0), b);
  const r90 = rotateBox(b, 90);
  assert.deepEqual(
    [r90.left, r90.right, r90.top, r90.bottom].map((v) => +v.toFixed(6)),
    [0.4, 0.8, 0.1, 0.7],
  );
  const r180 = rotateBox(b, 180);
  assert.deepEqual([r180.left, r180.right, r180.top, r180.bottom].map((v) => +v.toFixed(6)), [0.3, 0.9, 0.4, 0.8]);
  const r270 = rotateBox(b, 270);
  assert.deepEqual([r270.left, r270.right, r270.top, r270.bottom].map((v) => +v.toFixed(6)), [0.2, 0.6, 0.3, 0.9]);
  // Four quarter turns are the identity.
  const back = rotateBox(rotateBox(r270, 90), 0);
  assert.deepEqual([back.left, back.right, back.top, back.bottom].map((v) => +v.toFixed(6)), [0.1, 0.7, 0.2, 0.6]);
});

test('fitContent: content width fills the pane minus gutters, and is centred', () => {
  const box = normalizeBox({ left: 100, right: 500, top: 0, bottom: 800 }, 600, 800);
  const { scale, offset } = fitContent(box, 600, 1000, 20);
  // 400 units of content → 960 px.
  assert.ok(Math.abs(scale - 2.4) < 1e-9);
  // Content starts at 100 * 2.4 = 240 px into the page; it must start at the gutter.
  assert.ok(Math.abs(offset + 240 - 20) < 1e-9);
  // ...and end at pane width minus gutter.
  assert.ok(Math.abs(offset + 500 * scale - 980) < 1e-9);
});

test('fitPage: whole page fits in both directions', () => {
  assert.equal(fitPage(600, 800, 1000, 420, 10), 0.5);
  assert.equal(fitPage(600, 800, 320, 2000, 10), 0.5);
});
