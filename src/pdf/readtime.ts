// The PDF status bar readout: "4 / 12 (18 min left)", from the words on each page (counted
// in the webview, see webview/pdf/readtime.ts) and how far down the current page the reader is.

export interface Reading {
  /** Body words on each page (0 from the References heading on). */
  words: number[];
  /** 0-based page of the References heading, or null. */
  refsPage: number | null;
}

/** Fewer words than this per page on average means there's no real text layer (a scan). */
const MIN_WORDS_PER_PAGE = 20;

export function hasText(r: Reading): boolean {
  const total = r.words.reduce((a, b) => a + b, 0);
  return total >= MIN_WORDS_PER_PAGE * Math.max(1, r.words.length);
}

/** Words still to read from `page` (0-based), `within` (0–1) of the way down it. */
export function wordsLeft(words: readonly number[], page: number, within: number): number {
  if (page >= words.length) return 0;
  const p = Math.max(0, page);
  let left = (words[p] ?? 0) * (1 - Math.min(1, Math.max(0, within)));
  for (let i = p + 1; i < words.length; i++) left += words[i];
  return left;
}

export function formatMinutes(min: number): string {
  if (min < 1) return '<1 min';
  const m = Math.round(min);
  if (m < 60) return `${m} min`;
  const h = Math.floor(m / 60);
  return m % 60 ? `${h} h ${m % 60} min` : `${h} h`;
}

export interface Status {
  text: string;
  tooltip: string;
}

/**
 * The status bar text and tooltip. `page` is 1-based (as shown), `top`/`within` are where the top
 * of the view is (0-based page and fraction), which is what the time left counts from. `zoom` is a percentage.
 */
export function readingStatus(
  page: number,
  pages: number,
  top: { page: number; within: number },
  reading: Reading | undefined,
  wpm: number,
  zoom: number,
): Status {
  const counter = `${page} / ${pages}`;
  if (!reading) return { text: `$(book) ${counter}`, tooltip: `Page ${page} of ${pages}, at ${zoom}% zoom. Counting words…` };
  if (!hasText(reading)) {
    return { text: `$(book) ${counter}`, tooltip: `Page ${page} of ${pages}, at ${zoom}% zoom. No text layer (a scan?), so no read time.` };
  }
  const total = reading.words.reduce((a, b) => a + b, 0);
  const left = wordsLeft(reading.words, top.page, top.within);
  const leftText = left < wpm / 4 ? 'done' : `${formatMinutes(left / wpm)} left`;
  // Appendices usually follow the references, so this says where counting stopped rather than
  // calling every later page a reference.
  const refs = reading.refsPage === null ? '' : ` Counting stops at References on page ${reading.refsPage + 1}.`;
  return {
    text: `$(book) ${counter} (${leftText})`,
    tooltip:
      `Page ${page} of ${pages}, at ${zoom}% zoom. ` +
      `About ${formatMinutes(total / wpm)} for the whole paper (${total.toLocaleString('en-GB')} words at ${wpm} words a minute), ` +
      `${formatMinutes(left / wpm)} from here.${refs} Click to go to a page.`,
  };
}
