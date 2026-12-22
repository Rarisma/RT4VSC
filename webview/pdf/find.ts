// Text search over pdf.js text content. Each page's text items are flattened into one
// lower-cased, whitespace-collapsed string, with a map from every character back to the item and
// offset it came from. Item i is the i-th span pdf.js's TextLayer creates (TextLayer makes one
// span per item that has `str`, in order), so a match maps straight onto DOM ranges.
// Pure (no DOM), tested in test/find.test.ts.

export interface TextItemLike {
  str: string;
  hasEOL?: boolean;
}

export interface PageText {
  text: string;
  /** For each char of `text`: the item index it came from, or -1 for an inserted line break. */
  item: Int32Array;
  /** For each char of `text`: the offset inside that item's `str`. */
  offset: Int32Array;
}

export interface Match {
  page: number;
  start: number;
  end: number;
}

/** A span of one text item covered by a match: str.slice(from, to) of item `item`. */
export interface ItemSpan {
  item: number;
  from: number;
  to: number;
}

const isSpace = (c: string) => /\s/.test(c);

export function normalizeQuery(q: string): string {
  let out = '';
  for (const c of q.trim()) {
    if (isSpace(c)) {
      if (!out.endsWith(' ')) out += ' ';
    } else out += c.toLowerCase();
  }
  return out;
}

/**
 * Flattens a page's text items. `items` should be only the entries that have `str` (pdf.js also
 * puts marked-content markers in the list; TextLayer skips those, and so must the caller).
 * A line-ending hyphen followed by a line break is dropped, so "exam-\nple" matches "example".
 */
export function buildPageText(items: TextItemLike[]): PageText {
  const chars: string[] = [];
  const itemOf: number[] = [];
  const offOf: number[] = [];
  const push = (c: string, i: number, o: number) => {
    chars.push(c);
    itemOf.push(i);
    offOf.push(o);
  };
  const lastIsSpace = () => chars.length === 0 || chars[chars.length - 1] === ' ';
  items.forEach((it, i) => {
    const s = it.str ?? '';
    for (let o = 0; o < s.length; o++) {
      const c = s[o];
      if (isSpace(c)) {
        if (!lastIsSpace()) push(' ', i, o);
      } else {
        for (const l of c.toLowerCase()) push(l, i, o);
      }
    }
    if (it.hasEOL) {
      if (chars.length && chars[chars.length - 1] === '-' && /\w/.test(chars[chars.length - 2] ?? '')) {
        // Hyphenated line break: mark the hyphen for removal so the word joins across the break.
        chars[chars.length - 1] = '­';
      } else if (!lastIsSpace()) push(' ', -1, 0);
    }
  });
  // Soft hyphens are dropped from the searchable text; their item mapping goes with them.
  const keep = chars.map((c) => c !== '­');
  const text = chars.filter((_, k) => keep[k]).join('');
  const item = Int32Array.from(itemOf.filter((_, k) => keep[k]));
  const offset = Int32Array.from(offOf.filter((_, k) => keep[k]));
  return { text, item, offset };
}

/** All non-overlapping matches of a normalized query in one page. */
export function findInPage(page: PageText, query: string, pageIndex: number): Match[] {
  const out: Match[] = [];
  if (!query) return out;
  for (let at = page.text.indexOf(query); at !== -1; at = page.text.indexOf(query, at + query.length)) {
    out.push({ page: pageIndex, start: at, end: at + query.length });
  }
  return out;
}

/** The item spans a match covers, one per item, in order. Inserted line breaks are skipped. */
export function matchSpans(page: PageText, m: Match): ItemSpan[] {
  const spans: ItemSpan[] = [];
  for (let k = m.start; k < m.end; k++) {
    const i = page.item[k];
    if (i < 0) continue;
    const o = page.offset[k];
    const last = spans[spans.length - 1];
    if (last && last.item === i) {
      last.from = Math.min(last.from, o);
      last.to = Math.max(last.to, o + 1);
    } else spans.push({ item: i, from: o, to: o + 1 });
  }
  return spans;
}
