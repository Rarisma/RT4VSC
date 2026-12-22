import { test } from 'node:test';
import * as assert from 'node:assert/strict';
import { cslToZotero, parseArxivAtom, parseIdentifier } from '../importers';
import { bibHtmlToText } from '../api';

test('parseIdentifier: DOIs in various shapes', () => {
  assert.deepEqual(parseIdentifier('10.1038/nature14539'), { kind: 'doi', doi: '10.1038/nature14539' });
  assert.deepEqual(parseIdentifier('https://doi.org/10.1038/nature14539'), { kind: 'doi', doi: '10.1038/nature14539' });
  assert.deepEqual(parseIdentifier('doi:10.1145/3442188.3445922.'), { kind: 'doi', doi: '10.1145/3442188.3445922' });
  assert.deepEqual(parseIdentifier('https://doi.org/10.1002%2Fanie.201915678'), { kind: 'doi', doi: '10.1002/anie.201915678' });
});

test('parseIdentifier: arXiv IDs, URLs and DOIs', () => {
  assert.deepEqual(parseIdentifier('1706.03762'), { kind: 'arxiv', id: '1706.03762' });
  assert.deepEqual(parseIdentifier('arXiv:2401.12345v3'), { kind: 'arxiv', id: '2401.12345' });
  assert.deepEqual(parseIdentifier('https://arxiv.org/abs/2401.12345v2'), { kind: 'arxiv', id: '2401.12345' });
  assert.deepEqual(parseIdentifier('https://arxiv.org/pdf/2401.12345.pdf'), { kind: 'arxiv', id: '2401.12345' });
  assert.deepEqual(parseIdentifier('hep-th/9901001'), { kind: 'arxiv', id: 'hep-th/9901001' });
  assert.deepEqual(parseIdentifier('10.48550/arXiv.1706.03762'), { kind: 'arxiv', id: '1706.03762' });
});

test('parseIdentifier: rejects junk', () => {
  assert.equal(parseIdentifier(''), undefined);
  assert.equal(parseIdentifier('attention is all you need'), undefined);
});

test('cslToZotero: Crossref journal article', () => {
  const item = cslToZotero({
    type: 'journal-article',
    title: 'Deep <i>learning</i>',
    author: [{ given: 'Yann', family: 'LeCun' }, { literal: 'Some Consortium' }],
    issued: { 'date-parts': [[2015, 5, 27]] },
    'container-title': ['Nature'],
    'short-container-title': ['Nature'],
    volume: '521',
    issue: '7553',
    page: '436-444',
    DOI: '10.1038/nature14539',
    URL: 'https://doi.org/10.1038/nature14539',
    ISSN: ['0028-0836', '1476-4687'],
    publisher: 'Springer',
    abstract: '<jats:title>Abstract</jats:title><jats:p>Deep learning allows…</jats:p>',
  });
  assert.equal(item.itemType, 'journalArticle');
  assert.equal(item.title, 'Deep learning');
  assert.equal(item.publicationTitle, 'Nature');
  assert.equal(item.date, '2015-05-27');
  assert.equal(item.ISSN, '0028-0836');
  assert.equal(item.abstractNote, 'Deep learning allows…');
  assert.deepEqual(item.creators, [
    { creatorType: 'author', firstName: 'Yann', lastName: 'LeCun' },
    { creatorType: 'author', name: 'Some Consortium' },
  ]);
  assert.equal(item.proceedingsTitle, undefined, 'fields invalid for the type are dropped');
  assert.equal(item.repository, undefined);
});

test('cslToZotero: arXiv preprint via DataCite', () => {
  const item = cslToZotero(
    { type: 'article', title: 'Attention Is All You Need', publisher: 'arXiv', issued: { 'date-parts': [[2017]] }, author: [{ given: 'Ashish', family: 'Vaswani' }] },
    '1706.03762',
  );
  assert.equal(item.itemType, 'preprint');
  assert.equal(item.repository, 'arXiv');
  assert.equal(item.archiveID, 'arXiv:1706.03762');
  assert.equal(item.url, 'https://arxiv.org/abs/1706.03762');
  assert.equal(item.DOI, '10.48550/arXiv.1706.03762');
  assert.equal(item.date, '2017');
  assert.equal(item.publicationTitle, undefined);
});

test('cslToZotero: chapter maps container to bookTitle', () => {
  const item = cslToZotero({ type: 'book-chapter', title: 'Ch', 'container-title': 'The Book', ISBN: ['978-3-16-148410-0'] });
  assert.equal(item.itemType, 'bookSection');
  assert.equal(item.bookTitle, 'The Book');
  assert.equal(item.ISBN, '978-3-16-148410-0');
});

test('bibHtmlToText', () => {
  assert.equal(
    bibHtmlToText('<div class="csl-bib-body"><div class="csl-entry">LeCun, Y. (2015). <i>Deep learning</i>. Nature &amp; Co.&#8217;s</div></div>'),
    'LeCun, Y. (2015). Deep learning. Nature & Co.’s',
  );
});

test('parseArxivAtom', () => {
  const xml = `<feed><entry><id>http://arxiv.org/abs/1706.03762v7</id><title>Attention Is All
    You Need</title><published>2017-06-12T17:57:34Z</published><summary> The dominant &amp; best </summary>
    <author><name>Ashish Vaswani</name></author><author>
      <name>Aidan N. Gomez</name></author><arxiv:doi xmlns:arxiv="x">10.1000/xyz</arxiv:doi></entry></feed>`;
  const item = cslToZotero(parseArxivAtom(xml, '1706.03762'), '1706.03762');
  assert.equal(item.title, 'Attention Is All You Need');
  assert.equal(item.date, '2017-06-12');
  assert.equal(item.abstractNote, 'The dominant & best');
  assert.deepEqual(item.creators?.[1], { creatorType: 'author', firstName: 'Aidan N.', lastName: 'Gomez' });
  assert.equal(item.extra, 'Published version DOI: 10.1000/xyz');
  assert.throws(() => parseArxivAtom('<feed></feed>', 'nope'));
});
