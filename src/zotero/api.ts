// Thin client for the Zotero Web API v3 (https://www.zotero.org/support/dev/web_api/v3/start).
// Deliberately free of any `vscode` import so it can be exercised from plain Node.

import { createHash } from 'node:crypto';

const BASE = 'https://api.zotero.org';

export interface Creator {
  creatorType: string;
  firstName?: string;
  lastName?: string;
  name?: string;
}

export interface ItemData {
  key?: string;
  version?: number;
  itemType: string;
  title?: string;
  creators?: Creator[];
  date?: string;
  DOI?: string;
  url?: string;
  abstractNote?: string;
  publicationTitle?: string;
  parentItem?: string;
  collections?: string[];
  tags?: { tag: string; type?: number }[];
  relations?: Record<string, unknown>;
  linkMode?: string;
  contentType?: string;
  filename?: string;
  md5?: string | null;
  mtime?: number | null;
  deleted?: number;
  [field: string]: unknown;
}

export interface ZoteroItem {
  key: string;
  version: number;
  meta: { creatorSummary?: string; parsedDate?: string; numChildren?: number };
  data: ItemData;
}

export interface ZoteroCollection {
  key: string;
  version: number;
  meta: { numItems?: number; numCollections?: number };
  data: { key: string; name: string; parentCollection: string | false };
}

export interface KeyInfo {
  userID: number;
  username: string;
  access: {
    user?: { library?: boolean; files?: boolean; notes?: boolean; write?: boolean };
    groups?: Record<string, { library?: boolean; write?: boolean }>;
  };
}

export class ZoteroError extends Error {
  constructor(message: string, readonly status?: number) {
    super(message);
  }
}

type FetchFn = typeof fetch;

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

function explain(status: number, body: string, path: string): string {
  switch (status) {
    case 403:
      return `Zotero refused access (403) for ${path}. Check that your API key has library access${/POST|PATCH|DELETE/.test(path) ? ' and write access' : ''}.`;
    case 404:
      return `Not found on zotero.org (404): ${path}`;
    case 412:
      return 'The item changed on zotero.org since it was loaded. Refresh and try again.';
    case 413:
      return 'Your Zotero file storage quota is full, so the file could not be uploaded.';
    default:
      return `Zotero API error ${status} on ${path}${body ? `: ${body.slice(0, 300)}` : ''}`;
  }
}

export class ZoteroClient {
  private backoffUntil = 0;

  /** @param libraryPrefix `users/<id>` or `groups/<id>` */
  constructor(
    private readonly apiKey: string,
    readonly libraryPrefix: string,
    private readonly fetchImpl: FetchFn = fetch,
  ) {}

  static async keyInfo(apiKey: string, fetchImpl: FetchFn = fetch): Promise<KeyInfo> {
    const res = await fetchImpl(`${BASE}/keys/current`, {
      headers: { 'Zotero-API-Key': apiKey, 'Zotero-API-Version': '3' },
    });
    if (res.status === 403 || res.status === 404) {
      throw new ZoteroError('That API key was rejected by zotero.org.', res.status);
    }
    if (!res.ok) throw new ZoteroError(explain(res.status, await res.text(), '/keys/current'), res.status);
    return (await res.json()) as KeyInfo;
  }

  /** Low-level request against the library prefix. Retries on 429/503 honouring Retry-After/Backoff. */
  async request(
    path: string,
    init: RequestInit & { query?: Record<string, string | number | undefined> } = {},
  ): Promise<Response> {
    const url = new URL(`${BASE}/${this.libraryPrefix}${path}`);
    for (const [k, v] of Object.entries(init.query ?? {})) {
      if (v !== undefined && v !== '') url.searchParams.set(k, String(v));
    }
    const headers = new Headers(init.headers);
    headers.set('Zotero-API-Key', this.apiKey);
    headers.set('Zotero-API-Version', '3');

    for (let attempt = 0; ; attempt++) {
      const wait = this.backoffUntil - Date.now();
      if (wait > 0) await sleep(wait);

      const res = await this.fetchImpl(url, { ...init, headers });
      const backoff = Number(res.headers.get('Backoff'));
      if (backoff > 0) this.backoffUntil = Date.now() + backoff * 1000;

      if ((res.status === 429 || res.status === 503) && attempt < 4) {
        const retryAfter = Number(res.headers.get('Retry-After'));
        await sleep(retryAfter > 0 ? retryAfter * 1000 : 1000 * 2 ** attempt);
        continue;
      }
      if (!res.ok && res.status !== 304 && !(init.redirect === 'manual' && res.status >= 300 && res.status < 400)) {
        const method = (init.method ?? 'GET').toUpperCase();
        throw new ZoteroError(explain(res.status, await res.text(), `${method} ${url.pathname}`), res.status);
      }
      return res;
    }
  }

  private async json<T>(path: string, query?: Record<string, string | number | undefined>): Promise<T> {
    return (await (await this.request(path, { query })).json()) as T;
  }

  /** Fetch every page of a multi-object endpoint. */
  async getAll<T>(path: string, query: Record<string, string | number | undefined> = {}): Promise<T[]> {
    const out: T[] = [];
    const limit = 100;
    for (let start = 0; ; start += limit) {
      const res = await this.request(path, { query: { ...query, limit, start } });
      const page = (await res.json()) as T[];
      out.push(...page);
      const total = Number(res.headers.get('Total-Results'));
      if (page.length < limit || (total && out.length >= total)) return out;
    }
  }

  collections(): Promise<ZoteroCollection[]> {
    return this.getAll<ZoteroCollection>('/collections', { sort: 'title' });
  }

  /** Top-level items (papers plus standalone attachments; standalone notes excluded). */
  topItems(opts: { collectionKey?: string; sort?: string; q?: string } = {}): Promise<ZoteroItem[]> {
    const path = opts.collectionKey ? `/collections/${opts.collectionKey}/items/top` : '/items/top';
    const sort = opts.sort ?? 'dateAdded';
    const direction = sort === 'dateAdded' || sort === 'dateModified' || sort === 'date' ? 'desc' : 'asc';
    return this.getAll<ZoteroItem>(path, {
      sort,
      direction,
      q: opts.q,
      qmode: opts.q ? 'titleCreatorYear' : undefined,
      itemType: '-note',
    });
  }

  children(itemKey: string): Promise<ZoteroItem[]> {
    return this.getAll<ZoteroItem>(`/items/${itemKey}/children`);
  }

  item(itemKey: string): Promise<ZoteroItem> {
    return this.json<ZoteroItem>(`/items/${itemKey}`);
  }

  /** Items whose fields (including DOI) mention `text`. Used for duplicate checks. */
  async findAnywhere(text: string): Promise<ZoteroItem[]> {
    return this.json<ZoteroItem[]>('/items', { q: text, qmode: 'everything', limit: 5 });
  }

  /** Create items; returns their new keys in input order. */
  async createItems(items: ItemData[]): Promise<string[]> {
    const res = await this.request('/items', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(items),
    });
    const body = (await res.json()) as {
      success?: Record<string, string>;
      failed?: Record<string, { code: number; message: string }>;
    };
    const failed = Object.values(body.failed ?? {});
    if (failed.length) throw new ZoteroError(`Zotero rejected the item: ${failed[0].message}`, failed[0].code);
    return items.map((_, i) => body.success?.[String(i)] as string);
  }

  /** Partial update of one item. Retries once with a fresh version on 412. */
  async patchItem(itemKey: string, version: number, patch: Partial<ItemData>): Promise<void> {
    const send = (v: number) =>
      this.request(`/items/${itemKey}`, {
        method: 'PATCH',
        headers: { 'Content-Type': 'application/json', 'If-Unmodified-Since-Version': String(v) },
        body: JSON.stringify(patch),
      });
    try {
      await send(version);
    } catch (e) {
      if (!(e instanceof ZoteroError && e.status === 412)) throw e;
      const fresh = await this.item(itemKey);
      await send(fresh.version);
    }
  }

  /** Permanently delete (skips the trash). Only used by the live test for cleanup. */
  async deletePermanently(item: ZoteroItem): Promise<void> {
    const fresh = await this.item(item.key);
    await this.request(`/items/${item.key}`, {
      method: 'DELETE',
      headers: { 'If-Unmodified-Since-Version': String(fresh.version) },
    });
  }

  /** Move to Zotero's trash (recoverable from zotero.org or the desktop app). */
  trash(item: ZoteroItem): Promise<void> {
    return this.patchItem(item.key, item.version, { deleted: 1 });
  }

  async removeFromCollection(item: ZoteroItem, collectionKey: string): Promise<void> {
    const fresh = await this.item(item.key);
    const collections = (fresh.data.collections ?? []).filter((c) => c !== collectionKey);
    await this.patchItem(item.key, fresh.version, { collections });
  }

  /** Download a stored attachment file. Throws a 404 ZoteroError if the file isn't on zotero.org. */
  async downloadFile(attachmentKey: string): Promise<Buffer> {
    const res = await this.request(`/items/${attachmentKey}/file`, { redirect: 'manual' });
    let fileRes = res;
    if (res.status >= 300 && res.status < 400) {
      const location = res.headers.get('Location');
      if (!location) throw new ZoteroError('Zotero returned a redirect without a location.');
      // Fetch the signed storage URL without our API key headers.
      fileRes = await this.fetchImpl(location);
      if (!fileRes.ok) throw new ZoteroError(`File download failed (${fileRes.status}).`, fileRes.status);
    }
    return Buffer.from(await fileRes.arrayBuffer());
  }

  /**
   * Upload a file as a new stored attachment (child of `parentItem`, or standalone in `collections`).
   * Implements the 4-step flow from the Zotero file upload docs. Returns the attachment key.
   */
  async uploadAttachment(opts: {
    filename: string;
    data: Buffer;
    contentType?: string;
    parentItem?: string;
    collections?: string[];
    title?: string;
  }): Promise<string> {
    const contentType = opts.contentType ?? 'application/pdf';
    const attachment: ItemData = {
      itemType: 'attachment',
      linkMode: 'imported_file',
      title: opts.title ?? opts.filename,
      accessDate: '',
      note: '',
      tags: [],
      relations: {},
      contentType,
      charset: '',
      filename: opts.filename,
    };
    if (opts.parentItem) attachment.parentItem = opts.parentItem;
    else attachment.collections = opts.collections ?? [];

    const [key] = await this.createItems([attachment]);
    const md5 = createHash('md5').update(opts.data).digest('hex');

    const form = (fields: Record<string, string>) => ({
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded', 'If-None-Match': '*' },
      body: new URLSearchParams(fields).toString(),
    });

    const authRes = await this.request(
      `/items/${key}/file`,
      form({ md5, filename: opts.filename, filesize: String(opts.data.length), mtime: String(Date.now()) }),
    );
    const auth = (await authRes.json()) as
      | { exists: 1 }
      | { url: string; contentType: string; prefix: string; suffix: string; uploadKey: string };
    if ('exists' in auth) return key;

    const body = Buffer.concat([Buffer.from(auth.prefix, 'utf8'), opts.data, Buffer.from(auth.suffix, 'utf8')]);
    const up = await this.fetchImpl(auth.url, {
      method: 'POST',
      headers: { 'Content-Type': auth.contentType },
      body,
    });
    if (up.status !== 201) {
      throw new ZoteroError(`Uploading the file to Zotero storage failed (${up.status}): ${(await up.text()).slice(0, 200)}`);
    }

    await this.request(`/items/${key}/file`, form({ upload: auth.uploadKey }));
    return key;
  }

  /** `format=bibtex` returns plain BibTeX; `format=bib` returns an HTML bibliography entry. */
  async formatted(itemKey: string, format: 'bibtex' | 'bib', style?: string): Promise<string> {
    const res = await this.request(`/items/${itemKey}`, { query: { format, style, linkwrap: format === 'bib' ? 0 : undefined } });
    return (await res.text()).trim();
  }
}

/** Collapse a Zotero HTML bibliography entry to plain text. */
export function bibHtmlToText(html: string): string {
  return html
    .replace(/<[^>]+>/g, '')
    .replace(/&amp;/g, '&')
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&#39;|&#x27;/g, "'")
    .replace(/&#(\d+);/g, (_, n) => String.fromCodePoint(Number(n)))
    .replace(/&#x([0-9a-f]+);/gi, (_, n) => String.fromCodePoint(parseInt(n, 16)))
    .replace(/\s+/g, ' ')
    .trim();
}
