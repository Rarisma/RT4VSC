// Words per page for the read-time estimate. Counting stops at the References heading: a paper's
// reference list can be a quarter of its pages and nobody reads it start to finish.

/** Words in a piece of text: runs of letters/digits (with inner apostrophes and hyphens). */
export function countWords(text: string): number {
  return text.match(/[\p{L}\p{N}][\p{L}\p{N}'’-]*/gu)?.length ?? 0;
}

/** pdf.js text items joined into lines (items end a line with hasEOL). */
export function itemsToLines(items: readonly { str?: string; hasEOL?: boolean }[]): string[] {
  const lines: string[] = [];
  let cur = '';
  for (const it of items) {
    if (typeof it.str !== 'string') continue;
    cur += it.str;
    if (it.hasEOL) {
      lines.push(cur);
      cur = '';
    }
  }
  if (cur) lines.push(cur);
  return lines;
}

/** A line that is just a reference-list heading: "References", "7 References", "REFERENCES", … */
const REFS_HEADING = /^\s*(?:(?:\d+|[IVX]+|[A-Z])\.?\s+)?(?:references|bibliography|literature cited|works cited|reference list)\s*:?\s*$/i;

export interface BodyWords {
  /** Words on each page, counting only what comes before the References heading. */
  words: number[];
  /** 0-based page the References heading is on, or null if none was found. */
  refsPage: number | null;
}

/**
 * Words per page of the paper's body. The heading is only looked for from 30% of the way in, so a
 * contents page listing "References" doesn't end the count on page 2.
 */
export function bodyWords(pages: readonly (readonly string[])[]): BodyWords {
  const from = Math.max(1, Math.floor(pages.length * 0.3));
  let refsPage: number | null = null;
  const words = pages.map((lines, p) => {
    if (refsPage !== null) return 0;
    let n = 0;
    for (const line of lines) {
      if (p >= from && REFS_HEADING.test(line)) {
        refsPage = p;
        break;
      }
      n += countWords(line);
    }
    return n;
  });
  return { words, refsPage };
}
