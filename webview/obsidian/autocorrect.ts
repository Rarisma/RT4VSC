// Autocorrect as in Word: a known typo is fixed when you finish the word (space or punctuation),
// keeping its capitalisation, and Backspace straight after puts your word back. Also stops double
// spaces in prose, and finds the ones already there ("Remove Double Spaces").
import { EditorState, Extension, Prec, StateEffect, StateField } from '@codemirror/state';
import { EditorView, keymap } from '@codemirror/view';
import { syntaxTree } from '@codemirror/language';

export interface AutocorrectConfig {
  enabled: boolean;
  doubleSpaces: boolean;
  /** wrong → right, lower case keys; merged over the built-in list. */
  words: Record<string, string>;
}

/** Common typing slips. Only ones that are never real words (so not "cant", "wont", "its"). */
export const BUILT_IN: Record<string, string> = {
  teh: 'the', hte: 'the', taht: 'that', thta: 'that', waht: 'what', wiht: 'with', whit: 'with', adn: 'and', nad: 'and',
  i: 'I', becuase: 'because', becasue: 'because', beacuse: 'because', thier: 'their', recieve: 'receive', recieved: 'received',
  seperate: 'separate', seperately: 'separately', definately: 'definitely', definatly: 'definitely', occured: 'occurred',
  occurence: 'occurrence', occurance: 'occurrence', untill: 'until', wich: 'which', alot: 'a lot', accomodate: 'accommodate',
  acheive: 'achieve', acheived: 'achieved', arguement: 'argument', beleive: 'believe', calender: 'calendar', commited: 'committed',
  concious: 'conscious', existance: 'existence', finaly: 'finally', foward: 'forward', goverment: 'government',
  independant: 'independent', liason: 'liaison', millenium: 'millennium', neccessary: 'necessary', necesary: 'necessary',
  noticable: 'noticeable', persistant: 'persistent', posession: 'possession', prefered: 'preferred', publically: 'publicly',
  recomend: 'recommend', refered: 'referred', relevent: 'relevant', succesful: 'successful', successfull: 'successful',
  tommorow: 'tomorrow', tomorow: 'tomorrow', truely: 'truly', wierd: 'weird', enviroment: 'environment', paramter: 'parameter',
  paramters: 'parameters', lenght: 'length', heigth: 'height', widht: 'width', reuslt: 'result', reuslts: 'results',
  resutls: 'results', anaylsis: 'analysis', analsyis: 'analysis', experiement: 'experiment', experiements: 'experiments',
  perfomance: 'performance', performace: 'performance', accross: 'across', agian: 'again', aslo: 'also', allready: 'already',
  basicly: 'basically', begining: 'beginning', beleived: 'believed', comparision: 'comparison', completly: 'completely',
  dependant: 'dependent', diffrent: 'different', differnt: 'different', embarass: 'embarrass', excercise: 'exercise',
  familar: 'familiar', fourty: 'forty', freind: 'friend', futher: 'further', garantee: 'guarantee', gaurd: 'guard',
  happend: 'happened', immediatly: 'immediately', knowlege: 'knowledge', medecine: 'medicine', mispell: 'misspell',
  occassion: 'occasion', oppurtunity: 'opportunity', paralel: 'parallel', particulary: 'particularly', peice: 'piece',
  posible: 'possible', potentialy: 'potentially', probabaly: 'probably', probaly: 'probably', realy: 'really',
  rember: 'remember', remeber: 'remember', sentance: 'sentence', similiar: 'similar', simlar: 'similar', sucess: 'success',
  supress: 'suppress', suprise: 'surprise', temperture: 'temperature', thrid: 'third', tounge: 'tongue', usualy: 'usually',
  wether: 'whether', writting: 'writing', dont: "don't", doesnt: "doesn't", didnt: "didn't", isnt: "isn't", arent: "aren't",
  wasnt: "wasn't", werent: "weren't", couldnt: "couldn't", wouldnt: "wouldn't", shouldnt: "shouldn't", hasnt: "hasn't",
  havent: "haven't", hadnt: "hadn't", youre: "you're", theyre: "they're", ive: "I've", im: "I'm", thats: "that's",
};

/** The correction for a typed word, in the word's capitalisation (Teh → The, TEH → THE). */
export function correctionFor(word: string, map: Record<string, string>): string | undefined {
  const lower = word.toLowerCase();
  if (!Object.prototype.hasOwnProperty.call(map, lower)) return undefined;
  const right = map[lower];
  if (right === word) return undefined;
  if (word.length > 1 && word === word.toUpperCase()) return right.toUpperCase();
  if (word[0] !== word[0].toLowerCase()) return right[0].toUpperCase() + right.slice(1);
  return right;
}

/** Syntax that isn't prose: no corrections or space fixing there. */
const NOT_PROSE = /^(InlineCode|FencedCode|CodeBlock|CodeText|CodeMark|CodeInfo|URL|Autolink|WikiLink|Embed|Tag|InlineMath|DisplayMath|HTMLTag|HTMLBlock|CommentBlock|ObsidianComment|LinkLabel|Table|TableRow|TableCell|TableDelimiter|LinkReference)$/;

function frontMatterEnd(state: EditorState): number {
  const doc = state.doc;
  if (doc.lines < 2 || doc.line(1).text !== '---') return 0;
  for (let i = 2; i <= doc.lines; i++) if (/^(---|\.\.\.)$/.test(doc.line(i).text)) return doc.line(i).to;
  return 0;
}

/** Whether `pos` is in prose (not code, math, links, tags, tables or front matter). */
export function inProse(state: EditorState, pos: number): boolean {
  if (pos <= frontMatterEnd(state)) return false;
  for (let n: { name: string; parent: any } | null = syntaxTree(state).resolveInner(pos, -1); n; n = n.parent) {
    if (NOT_PROSE.test(n.name)) return false;
  }
  return true;
}

/** Runs of two or more spaces between words in prose, in [from, to): the extra spaces. */
export function doubleSpaces(state: EditorState, from = 0, to = state.doc.length): { from: number; to: number }[] {
  const out: { from: number; to: number }[] = [];
  const doc = state.doc;
  for (let ln = doc.lineAt(from).number; ln <= doc.lineAt(to).number; ln++) {
    const line = doc.line(ln);
    for (const m of line.text.matchAll(/(?<=\S) {2,}(?=\S)/g)) {
      const a = line.from + m.index!;
      if (a < from || a >= to) continue;
      if (!inProse(state, a) || !inProse(state, a + m[0].length + 1)) continue;
      out.push({ from: a + 1, to: a + m[0].length });
    }
  }
  return out;
}

interface Correction {
  /** Where the corrected word starts, and the text before / after correcting (boundary included). */
  from: number;
  original: string;
  corrected: string;
}
const setLast = StateEffect.define<Correction | null>();
/** The correction just made, while Backspace can still undo it. */
const lastCorrection = StateField.define<Correction | null>({
  create: () => null,
  update(v, tr) {
    for (const e of tr.effects) if (e.is(setLast)) return e.value;
    if (!v) return v;
    // Anything else typed or moved: it can't be undone with Backspace any more.
    if (tr.docChanged || tr.selection) return null;
    return v;
  },
});

const BOUNDARY = /^[\s.,;:!?)\]}"'’”]$/;
const WORD_BEFORE = /[\p{L}']+$/u;

export function autocorrect(config: () => AutocorrectConfig): Extension {
  const input = EditorView.inputHandler.of((view, from, to, text) => {
    const c = config();
    if (from !== to || view.state.selection.ranges.length > 1) return false;
    const state = view.state;
    // A second space in prose does nothing (not at the start of a line: that's indentation).
    if (c.doubleSpaces && text === ' ') {
      const line = state.doc.lineAt(from);
      const before = state.sliceDoc(Math.max(line.from, from - 1), from);
      const after = state.sliceDoc(from, Math.min(line.to, from + 1));
      if ((before === ' ' || after === ' ') && /\S/.test(state.sliceDoc(line.from, from)) && inProse(state, from)) {
        if (after === ' ') view.dispatch({ selection: { anchor: from + 1 } }); // step over the existing space
        return true;
      }
    }
    if (!c.enabled || !BOUNDARY.test(text)) return false;
    const line = state.doc.lineAt(from);
    const m = WORD_BEFORE.exec(state.sliceDoc(line.from, from));
    if (!m) return false;
    const word = m[0].replace(/^'+/, '');
    const start = from - word.length;
    // Part of a longer token (snake_case, a path, an email): leave it.
    if (/[\w@/\\.-]/.test(state.sliceDoc(start - 1, start)) && !/\s/.test(state.sliceDoc(start - 1, start))) return false;
    const fix = correctionFor(word, { ...BUILT_IN, ...c.words });
    if (!fix || !inProse(state, start)) return false;
    view.dispatch({
      changes: { from: start, to: from, insert: fix + text },
      selection: { anchor: start + fix.length + text.length },
      effects: setLast.of({ from: start, original: word + text, corrected: fix + text }),
      userEvent: 'input.type',
    });
    return true;
  });

  const undo = Prec.high(
    keymap.of([
      {
        key: 'Backspace',
        run: (view) => {
          const last = view.state.field(lastCorrection, false);
          if (!last) return false;
          const end = last.from + last.corrected.length;
          if (view.state.selection.main.head !== end || view.state.sliceDoc(last.from, end) !== last.corrected) return false;
          view.dispatch({
            changes: { from: last.from, to: end, insert: last.original },
            selection: { anchor: last.from + last.original.length },
            effects: setLast.of(null),
            userEvent: 'delete.backward',
          });
          return true;
        },
      },
    ]),
  );

  return [lastCorrection, input, undo];
}
