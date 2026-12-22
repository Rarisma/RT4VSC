// Find and replace: the counting, seeding and wrap-around behind the find widget.
import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { EditorSelection, EditorState } from '@codemirror/state';
import { SearchQuery } from '@codemirror/search';
import { firstMatchFrom, problem, seedText, tally } from '../find';

/** `«` and `»` mark the selection. */
function state(doc: string): EditorState {
  const anchor = doc.indexOf('«');
  const text = doc.replace('«', '').replace('»', '');
  const head = anchor < 0 ? 0 : doc.replace('«', '').indexOf('»');
  return EditorState.create({ doc: text, selection: EditorSelection.single(Math.max(anchor, 0), head) });
}
const q = (search: string, more: Partial<ConstructorParameters<typeof SearchQuery>[0]> = {}) => new SearchQuery({ search, literal: true, ...more });

test('counts matches in the whole note and says which one is selected', () => {
  const s = state('The cat sat. «cat» food. **Cat** [[cat]]');
  assert.deepEqual(tally(s, q('cat')), { total: 4, current: 2 });
  assert.deepEqual(tally(s, q('cat', { caseSensitive: true })), { total: 3, current: 2 });
  assert.deepEqual(tally(s, q('dog')), { total: 0, current: 0 });
});

test('the current match is 0 when the selection is not on a match', () => {
  assert.deepEqual(tally(state('«ca»t cat'), q('cat')), { total: 2, current: 0 });
});

test('whole word and regex queries count like the editor highlights', () => {
  const s = state('flower flowers flower-like');
  assert.equal(tally(s, q('flower', { wholeWord: true })).total, 2);
  assert.equal(tally(s, q('flowe?rs?', { regexp: true })).total, 3);
});

test('a short one-line selection seeds the search; otherwise the last search stays', () => {
  assert.equal(seedText(state('see «Red-Oak» here'), 'old'), 'Red-Oak');
  assert.equal(seedText(state('no selection'), 'old'), 'old');
  assert.equal(seedText(state('«two\nlines»'), 'old'), 'old');
});

test('find as you type starts at the cursor and wraps to the top', () => {
  const s = state('alpha beta alpha beta');
  assert.deepEqual(firstMatchFrom(s, q('alpha'), 3), { from: 11, to: 16 });
  assert.deepEqual(firstMatchFrom(s, q('alpha'), 12), { from: 0, to: 5 });
  assert.equal(firstMatchFrom(s, q('gamma'), 0), null);
});

test('an empty box says nothing and a bad regex says so', () => {
  assert.equal(problem({ search: '', regexp: false }), '');
  assert.equal(problem({ search: '(unclosed', regexp: true }), 'Invalid pattern');
  assert.equal(problem({ search: '(unclosed', regexp: false }), null);
  assert.equal(problem({ search: 'a+', regexp: true }), null);
});
