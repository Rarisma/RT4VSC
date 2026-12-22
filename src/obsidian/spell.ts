// Spell checking for the Obsidian editor. VS Code turns Chromium's spell checker off in webviews,
// so this runs Hunspell dictionaries (via nspell) in the extension host, shared by every note.
import * as fs from 'fs';
import * as path from 'path';
import nspell from 'nspell';

/** `en` accepts British and American spellings both (colour and color); the others are
 * strict. */
export type SpellLanguage = 'en' | 'en-GB' | 'en-US';
type Dict = 'en-GB' | 'en-US';

const DICTS: Record<SpellLanguage, Dict[]> = { en: ['en-GB', 'en-US'], 'en-GB': ['en-GB'], 'en-US': ['en-US'] };

export class SpellChecker {
  private readonly checkers = new Map<Dict, ReturnType<typeof nspell>>();
  private extra = new Set<string>();
  private personal: string | undefined;

  /** `dictDir` holds one folder per language with index.aff and index.dic. `wordLists` are extra
   * word lists in nspell's personal-dictionary format (one word per line; `word/model` gives `word`
   * the same endings as `model`), e.g. the bundled technical vocabulary. */
  constructor(
    private readonly dictDir: string,
    private readonly wordLists: readonly string[] = [],
  ) {}

  /** Words the user added ("Add to dictionary"); applied on top of the language's dictionary. */
  setUserWords(words: readonly string[]): void {
    this.extra = new Set(words);
    for (const c of this.checkers.values()) for (const w of words) c.add(w);
  }

  private personalText(): string {
    if (this.personal === undefined) {
      this.personal = this.wordLists
        .map((f) => {
          try {
            return fs.readFileSync(f, 'utf8');
          } catch (e) {
            console.error(`[RT4VSC] couldn't read word list ${f}`, e);
            return '';
          }
        })
        .join('\n')
        .split('\n')
        .map((l) => l.replace(/#.*/, '').trim())
        .filter(Boolean)
        .join('\n');
    }
    return this.personal;
  }

  private dict(lang: Dict): ReturnType<typeof nspell> {
    let c = this.checkers.get(lang);
    if (!c) {
      const dir = path.join(this.dictDir, lang);
      c = nspell(fs.readFileSync(path.join(dir, 'index.aff')), fs.readFileSync(path.join(dir, 'index.dic')));
      const personal = this.personalText();
      if (personal) c.personal(personal);
      for (const w of this.extra) c.add(w);
      this.checkers.set(lang, c);
    }
    return c;
  }

  private correct(lang: SpellLanguage, word: string): boolean {
    const ok = (w: string) =>
      DICTS[lang].some((d) => {
        const c = this.dict(d);
        return c.correct(w) || c.correct(w.toLowerCase());
      });
    if (ok(word)) return true;
    // Possessives of words the dictionary knows (kernel's) are fine.
    const base = word.replace(/['’]s$/, '');
    return base !== word && base.length > 1 && ok(base);
  }

  /** The words from the list that aren't spelled correctly. */
  misspelled(lang: SpellLanguage, words: readonly string[]): string[] {
    return words.filter((w) => !this.correct(lang, w));
  }

  suggest(lang: SpellLanguage, word: string): string[] {
    const seen = new Set<string>();
    for (const d of DICTS[lang]) for (const s of this.dict(d).suggest(word)) seen.add(s);
    return [...seen].slice(0, 7);
  }
}
