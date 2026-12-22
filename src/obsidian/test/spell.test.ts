import * as assert from 'node:assert/strict';
import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { test } from 'node:test';
import { SpellChecker } from '../spell';

// Lay the npm dictionaries out the way the build does (dist/obsidian/dict/<lang>/index.*).
const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'rt4vsc-dict-'));
for (const [lang, pkg] of [['en-GB', 'dictionary-en-gb'], ['en-US', 'dictionary-en']]) {
  fs.mkdirSync(path.join(dir, lang));
  for (const f of ['index.aff', 'index.dic']) fs.copyFileSync(path.join('node_modules', pkg, f), path.join(dir, lang, f));
}

test('British and American spellings, capitals, suggestions and user words', () => {
  const s = new SpellChecker(dir);
  assert.deepEqual(s.misspelled('en-GB', ['colour', 'harbour', 'color', 'Fourms', 'Stratified', "it's"]), ['color', 'Fourms']);
  assert.deepEqual(s.misspelled('en-US', ['colour', 'color']), ['colour']);
  assert.ok(s.suggest('en-GB', 'Fourms').includes('Forums'));
  s.setUserWords(['Zorblax', 'Quibblet']);
  assert.deepEqual(s.misspelled('en-GB', ['Zorblax', 'Quibblet', 'meetng']), ['meetng']);
  assert.deepEqual(s.misspelled('en-US', ['Quibblet']), [], 'user words survive switching language');
});

const TECH = path.join('media', 'obsidian', 'dict', 'technical.txt');

test('en accepts either spelling; strict variants still differ', () => {
  const s = new SpellChecker(dir);
  assert.deepEqual(s.misspelled('en', ['colour', 'color', 'harbour', 'harbor', 'labelling', 'labeling', 'optimise', 'optimize', 'meetng']), ['meetng']);
  assert.ok(s.suggest('en', 'harborr').some((w) => w === 'harbor' || w === 'harbour'));
});

test('technical vocabulary, with endings from model words', () => {
  const s = new SpellChecker(dir, [TECH]);
  const words = ['multimodal', 'softmax', 'subtask', 'subtasks', 'Subtasks', 'pretrained', 'convolutional', 'aleatoric', 'Jaccard', 'Hausdorff', 'ResNets', 'et', 'al', 'PyTorch', 'overfitting', 'segmentations'];
  assert.deepEqual(s.misspelled('en', words), []);
  // Typos stay flagged.
  assert.deepEqual(s.misspelled('en', ['recieve', 'inital', 'efficency', 'neccessarily', 'enviroment']), ['recieve', 'inital', 'efficency', 'neccessarily', 'enviroment']);
});

test('possessives of known words are accepted, of unknown words not', () => {
  const s = new SpellChecker(dir, [TECH]);
  assert.deepEqual(s.misspelled('en', ["kernel's", "model’s", "Zorblax's"]), ["Zorblax's"]);
});

test('a missing word list is reported, not fatal', () => {
  const s = new SpellChecker(dir, ['/nonexistent/words.txt']);
  assert.deepEqual(s.misspelled('en', ['colour']), []);
});
