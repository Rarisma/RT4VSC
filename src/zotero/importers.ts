// Turn a DOI / arXiv ID / URL into a Zotero item, using doi.org content negotiation
// (Crossref and DataCite both answer with CSL-JSON; arXiv papers have DataCite DOIs 10.48550/arXiv.<id>).

import type { Creator, ItemData } from './api';

export type Identifier = { kind: 'doi'; doi: string } | { kind: 'arxiv'; id: string };

const NEW_ARXIV = /^(\d{4}\.\d{4,5})(v\d+)?$/;
const OLD_ARXIV = /^([a-z-]+(?:\.[A-Z]{2})?\/\d{7})(v\d+)?$/;

export function parseIdentifier(raw: string): Identifier | undefined {
  let input = raw.trim();
  if (!input) return undefined;
  try {
    input = decodeURIComponent(input);
  } catch {
    /* leave malformed %-sequences as-is */
  }

  // arxiv.org/abs/2101.00001v2, arxiv.org/pdf/2101.00001.pdf, arXiv:2101.00001, bare IDs
  const url = input.match(/arxiv\.org\/(?:abs|pdf|html)\/([^?#\s]+)/i);
  const candidate = url ? url[1].replace(/\.pdf$/i, '') : input.replace(/^arxiv:\s*/i, '');
  for (const re of [NEW_ARXIV, OLD_ARXIV]) {
    const m = candidate.match(re);
    if (m) return { kind: 'arxiv', id: m[1] };
  }

  const doi = input.match(/(10\.\d{4,9}\/[^\s"<>]+)/);
  if (doi) {
    const clean = doi[1].replace(/[.,;:)\]}]+$/, '');
    const arx = clean.match(/^10\.48550\/arxiv\.(.+)$/i);
    if (arx) return { kind: 'arxiv', id: arx[1].replace(/v\d+$/, '') };
    return { kind: 'doi', doi: clean };
  }
  return undefined;
}

export function doiFor(id: Identifier): string {
  return id.kind === 'doi' ? id.doi : `10.48550/arXiv.${id.id}`;
}

// ---- CSL-JSON → Zotero ------------------------------------------------------

export interface CslName {
  family?: string;
  given?: string;
  literal?: string;
  name?: string;
}

export interface CslItem {
  type?: string;
  title?: string | string[];
  author?: CslName[];
  editor?: CslName[];
  issued?: { 'date-parts'?: (number | string)[][] };
  'published-print'?: { 'date-parts'?: (number | string)[][] };
  'published-online'?: { 'date-parts'?: (number | string)[][] };
  'container-title'?: string | string[];
  'container-title-short'?: string | string[];
  'short-container-title'?: string | string[];
  publisher?: string;
  'publisher-place'?: string;
  volume?: string | number;
  issue?: string | number;
  page?: string;
  DOI?: string;
  URL?: string;
  ISSN?: string | string[];
  ISBN?: string | string[];
  abstract?: string;
  language?: string;
  [k: string]: unknown;
}

export async function fetchCsl(doi: string, fetchImpl: typeof fetch = fetch): Promise<CslItem> {
  // doi.org → data.crosscite.org occasionally 404s on valid DOIs, so retry a couple of times.
  for (let attempt = 0; ; attempt++) {
    const res = await fetchImpl(`https://doi.org/${encodeURI(doi)}`, {
      headers: { Accept: 'application/vnd.citationstyles.csl+json' },
      redirect: 'follow',
    });
    if (res.ok) {
      const text = await res.text();
      try {
        return JSON.parse(text) as CslItem;
      } catch {
        throw new Error(`doi.org did not return citation data for ${doi}.`);
      }
    }
    if (attempt < 2 && (res.status === 404 || res.status >= 500)) {
      await new Promise((r) => setTimeout(r, 400 * (attempt + 1)));
      continue;
    }
    throw new Error(res.status === 404 ? `DOI not found: ${doi}` : `Looking up ${doi} failed (${res.status}).`);
  }
}

const xmlText = (s: string | undefined) =>
  s
    ?.replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&amp;/g, '&')
    .replace(/\s+/g, ' ')
    .trim();

/** Metadata straight from the arXiv API, as a CSL-ish record. */
export async function fetchArxivCsl(id: string, fetchImpl: typeof fetch = fetch): Promise<CslItem> {
  const res = await fetchImpl(`https://export.arxiv.org/api/query?id_list=${encodeURIComponent(id)}`);
  if (!res.ok) throw new Error(`arXiv lookup failed (${res.status}).`);
  return parseArxivAtom(await res.text(), id);
}

export function parseArxivAtom(xml: string, id: string): CslItem {
  const entry = xml.match(/<entry>([\s\S]*?)<\/entry>/)?.[1];
  const title = xmlText(entry?.match(/<title>([\s\S]*?)<\/title>/)?.[1]);
  if (!entry || !title) throw new Error(`arXiv has no paper with ID ${id}.`);
  const published = entry.match(/<published>(\d{4})-(\d{2})-(\d{2})/);
  const author = [...entry.matchAll(/<author>\s*<name>([\s\S]*?)<\/name>/g)].map((m) => {
    const full = xmlText(m[1])!;
    const cut = full.lastIndexOf(' ');
    return cut > 0 ? { given: full.slice(0, cut), family: full.slice(cut + 1) } : { literal: full };
  });
  const journalDoi = xmlText(entry.match(/<arxiv:doi[^>]*>([\s\S]*?)<\/arxiv:doi>/)?.[1]);
  return {
    type: 'article',
    title,
    author,
    abstract: xmlText(entry.match(/<summary>([\s\S]*?)<\/summary>/)?.[1]),
    issued: published ? { 'date-parts': [[+published[1], +published[2], +published[3]]] } : undefined,
    publisher: 'arXiv',
    // Keep the arXiv DOI on the item; note the journal version's DOI if arXiv knows one.
    DOI: `10.48550/arXiv.${id}`,
    note: journalDoi ? `Published version DOI: ${journalDoi}` : undefined,
  };
}

/** Resolve an identifier to a Zotero item, using arXiv's own API if doi.org can't answer for an arXiv ID. */
export async function lookup(id: Identifier, fetchImpl: typeof fetch = fetch): Promise<ItemData> {
  if (id.kind === 'doi') return cslToZotero(await fetchCsl(id.doi, fetchImpl));
  let csl: CslItem;
  try {
    csl = await fetchCsl(doiFor(id), fetchImpl);
  } catch {
    csl = await fetchArxivCsl(id.id, fetchImpl);
  }
  return cslToZotero(csl, id.id);
}

const TYPE_MAP: Record<string, string> = {
  'journal-article': 'journalArticle',
  'article-journal': 'journalArticle',
  'proceedings-article': 'conferencePaper',
  'paper-conference': 'conferencePaper',
  book: 'book',
  monograph: 'book',
  'edited-book': 'book',
  'reference-book': 'book',
  'book-chapter': 'bookSection',
  chapter: 'bookSection',
  'book-section': 'bookSection',
  dissertation: 'thesis',
  thesis: 'thesis',
  report: 'report',
  'posted-content': 'preprint',
  preprint: 'preprint',
  article: 'preprint', // DataCite (arXiv, Zenodo…) uses plain "article"
};

// Valid fields per Zotero item type (from https://api.zotero.org/items/new?itemType=…).
// Anything not listed is dropped so Zotero doesn't reject the item.
const COMMON = ['title', 'abstractNote', 'date', 'url', 'language', 'libraryCatalog', 'extra', 'accessDate'];
const FIELDS: Record<string, string[]> = {
  journalArticle: [...COMMON, 'publicationTitle', 'publisher', 'place', 'volume', 'issue', 'pages', 'journalAbbreviation', 'DOI', 'ISSN'],
  conferencePaper: [...COMMON, 'series', 'proceedingsTitle', 'conferenceName', 'publisher', 'place', 'volume', 'issue', 'pages', 'DOI', 'ISBN', 'ISSN'],
  book: [...COMMON, 'series', 'publisher', 'place', 'volume', 'edition', 'numPages', 'ISBN', 'DOI', 'ISSN'],
  bookSection: [...COMMON, 'series', 'bookTitle', 'publisher', 'place', 'volume', 'edition', 'pages', 'ISBN', 'DOI', 'ISSN'],
  thesis: [...COMMON, 'university', 'place', 'thesisType', 'numPages', 'DOI', 'ISBN', 'ISSN'],
  report: [...COMMON, 'institution', 'place', 'reportNumber', 'reportType', 'pages', 'DOI', 'ISBN', 'ISSN'],
  preprint: [...COMMON, 'repository', 'archiveID', 'place', 'DOI'],
};

const first = (v: string | string[] | undefined): string | undefined => (Array.isArray(v) ? v[0] : v) || undefined;

export function stripMarkup(s: string | undefined): string | undefined {
  if (!s) return undefined;
  return s
    .replace(/<jats:title>.*?<\/jats:title>/gi, '')
    .replace(/<[^>]+>/g, ' ')
    .replace(/&amp;/g, '&')
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/\s+/g, ' ')
    .trim() || undefined;
}

function cslDate(csl: CslItem): string | undefined {
  const parts = (csl.issued ?? csl['published-print'] ?? csl['published-online'])?.['date-parts']?.[0];
  if (!parts || parts[0] === undefined || parts[0] === null) return undefined;
  return parts
    .slice(0, 3)
    .map((p, i) => (i === 0 ? String(p) : String(p).padStart(2, '0')))
    .join('-');
}

function cslNames(names: CslName[] | undefined, creatorType: string): Creator[] {
  return (names ?? []).map((n) =>
    n.family || n.given
      ? { creatorType, firstName: n.given ?? '', lastName: n.family ?? '' }
      : { creatorType, name: n.literal ?? n.name ?? '' },
  );
}

export function cslToZotero(csl: CslItem, arxivId?: string): ItemData {
  const itemType = arxivId ? 'preprint' : TYPE_MAP[csl.type ?? ''] ?? 'journalArticle';
  // Crossref chapters/proceedings often list [series, book]: the last entry is the book itself.
  const containers = ([] as string[]).concat(csl['container-title'] ?? []);
  const container = stripMarkup(containers[containers.length - 1]);
  const series = containers.length > 1 ? stripMarkup(containers[0]) : undefined;
  const subtitle = stripMarkup(first(csl.subtitle as string | string[] | undefined));
  const mainTitle = stripMarkup(first(csl.title));
  const title = mainTitle && subtitle && !mainTitle.includes(subtitle) ? `${mainTitle}: ${subtitle}` : mainTitle;
  const doi = csl.DOI ?? (arxivId ? `10.48550/arXiv.${arxivId}` : undefined);

  const fields: Record<string, string | undefined> = {
    title,
    series,
    abstractNote: stripMarkup(csl.abstract),
    date: cslDate(csl),
    url: arxivId ? `https://arxiv.org/abs/${arxivId}` : csl.URL,
    language: csl.language,
    libraryCatalog: arxivId ? 'arXiv.org' : 'DOI.org',
    publicationTitle: container,
    proceedingsTitle: container,
    bookTitle: container,
    journalAbbreviation: stripMarkup(first(csl['container-title-short'] ?? csl['short-container-title'])),
    publisher: csl.publisher,
    university: csl.publisher,
    institution: csl.publisher,
    place: csl['publisher-place'],
    volume: csl.volume?.toString(),
    issue: csl.issue?.toString(),
    pages: csl.page,
    DOI: doi,
    ISSN: first(csl.ISSN),
    ISBN: first(csl.ISBN),
    repository: arxivId ? 'arXiv' : csl.publisher,
    archiveID: arxivId ? `arXiv:${arxivId}` : undefined,
    extra: typeof csl.note === 'string' ? csl.note : undefined,
  };

  const item: ItemData = {
    itemType,
    creators: [...cslNames(csl.author, 'author'), ...cslNames(csl.editor, 'editor')],
    tags: [],
    collections: [],
    relations: {},
  };
  for (const f of FIELDS[itemType]) {
    const v = fields[f];
    if (v) item[f] = v;
  }
  return item;
}
