// End-to-end check against the real Zotero web API. Skipped unless ZOTERO_API_KEY is set.
// Creates a throwaway item + PDF attachment, reads them back, then permanently deletes them.
import { test } from 'node:test';
import * as assert from 'node:assert/strict';
import { ZoteroClient } from '../api';
import { lookup, parseIdentifier } from '../importers';

const apiKey = process.env.ZOTERO_API_KEY;

test('live round trip against api.zotero.org', { skip: !apiKey && 'set ZOTERO_API_KEY to run' }, async (t) => {
  const info = await ZoteroClient.keyInfo(apiKey!);
  assert.ok(info.access.user?.library, 'key needs library access');
  assert.ok(info.access.user?.write, 'key needs write access');
  const z = new ZoteroClient(apiKey!, `users/${info.userID}`);

  const cols = await z.collections();
  const top = await z.topItems({ sort: 'dateAdded' });
  t.diagnostic(`library has ${top.length} top-level items, ${cols.length} collections`);

  const item = await lookup(parseIdentifier('10.1038/nature14539')!);
  item.title = `[rt4vsc live test] ${item.title}`;
  item.tags = [{ tag: 'rari-zotero-test' }];
  const [key] = await z.createItems([item]);
  try {
    const pdf = Buffer.from(
      '%PDF-1.1\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj 2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj ' +
        '3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n' +
        `% ${Date.now()}`,
    );
    const attKey = await z.uploadAttachment({ parentItem: key, filename: 'live-test.pdf', data: pdf });

    const kids = await z.children(key);
    assert.ok(kids.some((k) => k.key === attKey), 'attachment listed as child');
    const back = await z.downloadFile(attKey);
    assert.equal(back.toString(), pdf.toString(), 'downloaded bytes match upload');

    const bib = await z.formatted(key, 'bibtex');
    assert.match(bib, /@article\{/);

    const found = await z.topItems({ q: 'rt4vsc live test' });
    assert.ok(found.some((i) => i.key === key), 'search finds the item');

    await z.trash(await z.item(key));
    assert.equal((await z.item(key)).data.deleted, 1, 'item is in the trash');
  } finally {
    await z.deletePermanently(await z.item(key));
  }
});
