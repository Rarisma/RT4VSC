import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { formatMinutes, hasText, readingStatus, wordsLeft } from '../readtime';

test('words left counts the rest of the current page and every later page', () => {
  const words = [400, 600, 500, 0];
  assert.equal(wordsLeft(words, 0, 0), 1500);
  assert.equal(wordsLeft(words, 1, 0.5), 300 + 500);
  assert.equal(wordsLeft(words, 2, 1), 0);
  assert.equal(wordsLeft(words, 9, 0), 0);
  assert.equal(wordsLeft(words, 1, -3), 1100); // clamped
});

test('minutes are formatted for a status bar', () => {
  assert.equal(formatMinutes(0.4), '<1 min');
  assert.equal(formatMinutes(17.6), '18 min');
  assert.equal(formatMinutes(60), '1 h');
  assert.equal(formatMinutes(95), '1 h 35 min');
});

test('a scan with no text layer gets a page counter only', () => {
  assert.equal(hasText({ words: [0, 3, 0], refsPage: null }), false);
  const s = readingStatus(2, 3, { page: 1, within: 0 }, { words: [0, 3, 0], refsPage: null }, 200, 65);
  assert.equal(s.text, '$(book) 2 / 3');
  assert.match(s.tooltip, /No text layer/);
});

test('status shows the time left and explains it', () => {
  const reading = { words: [2000, 2000, 2000, 0, 0], refsPage: 3 };
  const s = readingStatus(2, 5, { page: 1, within: 0.5 }, reading, 200, 65);
  assert.equal(s.text, '$(book) 2 / 5 (15 min left)');
  assert.match(s.tooltip, /^Page 2 of 5, at 65% zoom\. /);
  assert.match(s.tooltip, /About 30 min for the whole paper \(6,000 words at 200 words a minute\), 15 min from here/);
  assert.match(s.tooltip, /Counting stops at References on page 4\./);
});

test('past the last counted words it says done; before counting it says so', () => {
  const reading = { words: [2000, 2000, 0], refsPage: 2 };
  assert.equal(readingStatus(3, 3, { page: 2, within: 0 }, reading, 200, 65).text, '$(book) 3 / 3 (done)');
  assert.match(readingStatus(1, 3, { page: 0, within: 0 }, undefined, 200, 65).tooltip, /Counting words/);
});
