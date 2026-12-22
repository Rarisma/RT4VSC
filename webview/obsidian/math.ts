// Writing math in the Obsidian editor. Rendered math swaps back to its source when the cursor
// enters it, which used to leave you typing LaTeX blind. Like Obsidian, this shows the rendered
// result while you edit (under a display block, in a tooltip for inline math), completes
// \commands, and pairs $…$ and {…}. KaTeX runs right here in the webview so the preview keeps up
// with typing (and works even when the extension host is unreachable).
import katex from 'katex';
import { EditorSelection, EditorState, Extension, Range, StateEffect, StateField } from '@codemirror/state';
import { Decoration, DecorationSet, EditorView, Tooltip, WidgetType, keymap, showTooltip } from '@codemirror/view';
import { syntaxTree } from '@codemirror/language';
import { Completion, CompletionContext, CompletionResult, autocompletion, snippetCompletion } from '@codemirror/autocomplete';

export interface MathAt {
  from: number;
  to: number;
  /** The LaTeX between the delimiters. */
  tex: string;
  display: boolean;
  /** Display math that has whole lines to itself (gets a block preview rather than a tooltip). */
  block: boolean;
}

const DELIMS: [string, string, boolean][] = [
  ['$$', '$$', true],
  ['\\[', '\\]', true],
  ['\\(', '\\)', false],
  ['$', '$', false],
];

/** Splits math source into its delimiters and content. */
export function stripDelimiters(src: string): { tex: string; display: boolean } {
  for (const [open, close, display] of DELIMS) {
    if (src.startsWith(open) && src.endsWith(close) && src.length >= open.length + close.length) {
      return { tex: src.slice(open.length, src.length - close.length), display };
    }
  }
  return { tex: src, display: false };
}

/** The math element the cursor is in (or right at the edge of), if any. */
export function mathAt(state: EditorState, pos: number): MathAt | null {
  const tree = syntaxTree(state);
  for (const side of [-1, 1] as const) {
    for (let n: ReturnType<typeof tree.resolveInner> | null = tree.resolveInner(pos, side); n; n = n.parent) {
      if (n.name !== 'InlineMath' && n.name !== 'DisplayMath') continue;
      const { tex, display } = stripDelimiters(state.doc.sliceString(n.from, n.to));
      const block = n.name === 'DisplayMath' && state.doc.lineAt(n.from).from === n.from && state.doc.lineAt(n.to).to === n.to;
      return { from: n.from, to: n.to, tex, display, block };
    }
  }
  return null;
}

function render(tex: string, display: boolean): HTMLElement {
  const el = document.createElement(display ? 'div' : 'span');
  el.className = 'rt-math-preview-body';
  if (!tex.trim()) {
    el.classList.add('is-empty');
    el.textContent = 'Type LaTeX, e.g. \\frac{a}{b}';
    return el;
  }
  try {
    katex.render(tex, el, { displayMode: display, throwOnError: false, strict: 'ignore', trust: false, output: 'htmlAndMathml' });
  } catch (e) {
    el.classList.add('is-error');
    el.textContent = String(e instanceof Error ? e.message : e);
  }
  return el;
}

class PreviewWidget extends WidgetType {
  constructor(readonly tex: string) {
    super();
  }
  eq(other: PreviewWidget): boolean {
    return other.tex === this.tex;
  }
  toDOM(): HTMLElement {
    const wrap = document.createElement('div');
    wrap.className = 'rt-math-preview is-block';
    wrap.appendChild(render(this.tex, true));
    return wrap;
  }
  ignoreEvent(): boolean {
    return false;
  }
}

const setFocus = StateEffect.define<boolean>();
const hasFocus = StateField.define<boolean>({
  create: () => false,
  update: (v, tr) => tr.effects.reduce((acc, e) => (e.is(setFocus) ? e.value : acc), v),
});

/** Where the cursor's math is, recomputed on every edit/move. Only while the editor has focus:
 * unfocused, Live Preview shows the rendered math itself. */
const current = StateField.define<MathAt | null>({
  create: () => null,
  update(v, tr) {
    const focusChanged = tr.effects.some((e) => e.is(setFocus));
    if (!tr.docChanged && !tr.selection && !tr.reconfigured && !focusChanged) return v;
    const sel = tr.state.selection.main;
    if (!sel.empty || !tr.state.field(hasFocus)) return null;
    const m = mathAt(tr.state, sel.head);
    // Keep the same object while nothing changed, so the preview isn't rebuilt on every move.
    return m && v && m.from === v.from && m.to === v.to && m.tex === v.tex ? v : m;
  },
});

const blockPreview = StateField.define<DecorationSet>({
  create: () => Decoration.none,
  update(v, tr) {
    const m = tr.state.field(current);
    if (m === tr.startState.field(current) && !tr.docChanged) return v;
    if (!m || !m.block) return Decoration.none;
    const deco: Range<Decoration>[] = [Decoration.widget({ widget: new PreviewWidget(m.tex), block: true, side: 1 }).range(m.to)];
    return Decoration.set(deco);
  },
  provide: (f) => EditorView.decorations.from(f),
});

const inlinePreview = StateField.define<Tooltip | null>({
  create: () => null,
  update(v, tr) {
    const m = tr.state.field(current);
    if (m === tr.startState.field(current)) return v;
    if (!m || m.block) return null;
    return {
      pos: m.from,
      above: true,
      strictSide: false,
      arrow: false,
      create: () => {
        const dom = document.createElement('div');
        dom.className = 'rt-math-preview is-inline';
        dom.appendChild(render(m.tex, m.display));
        return { dom };
      },
    };
  },
  provide: (f) => showTooltip.from(f),
});

// ---- Completion -----------------------------------------------------------------------------------
const SYMBOLS = (
  'alpha beta gamma delta epsilon varepsilon zeta eta theta vartheta iota kappa lambda mu nu xi pi varpi rho varrho ' +
  'sigma varsigma tau upsilon phi varphi chi psi omega Gamma Delta Theta Lambda Xi Pi Sigma Upsilon Phi Psi Omega ' +
  'infty partial nabla cdot cdots ldots vdots ddots times div pm mp ast star circ bullet leq geq neq approx equiv sim simeq ' +
  'propto ll gg in notin ni subset subseteq supset supseteq cup cap setminus emptyset varnothing forall exists nexists neg ' +
  'land lor wedge vee to rightarrow leftarrow Rightarrow Leftarrow leftrightarrow iff implies mapsto uparrow downarrow ' +
  'sum prod coprod int iint oint lim limsup liminf sup inf max min arg det dim ker exp log ln sin cos tan sinh cosh tanh ' +
  'Pr top bot perp parallel mid nmid langle rangle lceil rceil lfloor rfloor lVert rVert vert Vert quad qquad ' +
  'prime dagger ell hbar aleph Re Im wp angle triangle square checkmark left right big Big bigg Bigg'
).split(' ');

// Placeholders are empty on purpose: a selected placeholder is a selection, and Live Preview
// renders math (hiding the source being typed) whenever there's a selection rather than a cursor.
const WITH_ARGS: [string, string, string][] = [
  ['frac', '\\frac{${}}{${}}', 'fraction'],
  ['dfrac', '\\dfrac{${}}{${}}', 'display fraction'],
  ['sqrt', '\\sqrt{${}}', 'square root'],
  ['binom', '\\binom{${}}{${}}', 'binomial'],
  ['mathbb', '\\mathbb{${}}', 'blackboard bold (ℝ, ℕ, 𝔼)'],
  ['mathcal', '\\mathcal{${}}', 'calligraphic'],
  ['mathbf', '\\mathbf{${}}', 'bold'],
  ['boldsymbol', '\\boldsymbol{${}}', 'bold symbol'],
  ['mathrm', '\\mathrm{${}}', 'upright'],
  ['text', '\\text{${}}', 'text'],
  ['operatorname', '\\operatorname{${}}', 'operator'],
  ['argmax', '\\operatorname*{arg\\,max}_{${}}', 'arg max'],
  ['argmin', '\\operatorname*{arg\\,min}_{${}}', 'arg min'],
  ['hat', '\\hat{${}}', 'hat'],
  ['bar', '\\bar{${}}', 'bar'],
  ['tilde', '\\tilde{${}}', 'tilde'],
  ['vec', '\\vec{${}}', 'vector arrow'],
  ['dot', '\\dot{${}}', 'dot'],
  ['overline', '\\overline{${}}', 'overline'],
  ['underbrace', '\\underbrace{${}}_{${}}', 'underbrace'],
  ['norm', '\\lVert ${} \\rVert', '‖x‖'],
  ['abs', '\\lvert ${} \\rvert', '|x|'],
  ['E', '\\mathbb{E}\\left[${}\\right]', 'expectation'],
  ['leftright', '\\left( ${} \\right)', 'sized parentheses'],
  ['aligned', '\\begin{aligned}\n${} &= ${} \\\\\n\\end{aligned}', 'aligned equations'],
  ['cases', '\\begin{cases}\n${} & \\text{if } ${} \\\\\n${} & \\text{otherwise}\n\\end{cases}', 'piecewise'],
  ['pmatrix', '\\begin{pmatrix}\n${} & ${} \\\\\n${} & ${}\n\\end{pmatrix}', 'matrix ( )'],
  ['bmatrix', '\\begin{bmatrix}\n${} & ${} \\\\\n${} & ${}\n\\end{bmatrix}', 'matrix [ ]'],
];

const COMPLETIONS: Completion[] = [
  ...WITH_ARGS.map(([label, tpl, detail]) => snippetCompletion(tpl, { label: '\\' + label, detail, type: 'function' })),
  ...SYMBOLS.filter((s) => !WITH_ARGS.some(([l]) => l === s)).map((s) => ({ label: '\\' + s, type: 'constant' })),
];

export function mathCompletions(context: CompletionContext): CompletionResult | null {
  if (!mathAt(context.state, context.pos)) return null;
  const word = context.matchBefore(/\\[a-zA-Z]*/);
  if (!word || (word.from === word.to && !context.explicit)) return null;
  return { from: word.from, options: COMPLETIONS, validFor: /^\\[a-zA-Z]*$/ };
}

// ---- Pairing -------------------------------------------------------------------------------------
const OPENS_PAIR = /[\s([{"'“‘]|^$/;
const CLOSES_PAIR = /[\s)\]},.;:!?"'”’]|^$/;

/** `$` pairs (and wraps a selection); typing over the closing one steps past it; `$` inside an
 * empty pair makes it a display pair. `{` pairs inside math. */
const pairing = EditorView.inputHandler.of((view, from, to, text) => {
  if (view.composing) return false;
  const { state } = view;
  const before = state.doc.sliceString(from - 1, from);
  const after = state.doc.sliceString(to, to + 1);
  const put = (insert: string, cursor: number) => {
    view.dispatch({ changes: { from, to, insert }, selection: EditorSelection.cursor(cursor), userEvent: 'input.type', scrollIntoView: true });
    return true;
  };
  if (text === '$') {
    if (from !== to) {
      const sel = state.doc.sliceString(from, to);
      view.dispatch({ changes: { from, to, insert: `$${sel}$` }, selection: EditorSelection.range(from + 1, to + 1), userEvent: 'input.type' });
      return true;
    }
    if (before === '$' && after === '$' && state.doc.sliceString(from - 2, from - 1) !== '$') return put('$$', from + 1);
    if (after === '$') {
      view.dispatch({ selection: EditorSelection.cursor(from + 1), userEvent: 'select' });
      return true;
    }
    if (OPENS_PAIR.test(before) && CLOSES_PAIR.test(after)) return put('$$', from + 1);
    return false;
  }
  if (from !== to || !mathAt(state, from)) return false;
  if (text === '{') return put('{}', from + 1);
  if (text === '}' && after === '}') {
    view.dispatch({ selection: EditorSelection.cursor(from + 1), userEvent: 'select' });
    return true;
  }
  return false;
});

/** Backspace in an empty `$|$` or `{|}` removes both halves. */
const unpair = keymap.of([
  {
    key: 'Backspace',
    run(view) {
      const sel = view.state.selection.main;
      if (!sel.empty) return false;
      const pair = view.state.doc.sliceString(sel.head - 1, sel.head + 1);
      if (pair !== '$$' && pair !== '{}') return false;
      if (pair === '{}' && !mathAt(view.state, sel.head)) return false;
      view.dispatch({ changes: { from: sel.head - 1, to: sel.head + 1 }, userEvent: 'delete.backward' });
      return true;
    },
  },
]);

export function mathEditing(): Extension {
  return [
    hasFocus,
    EditorView.focusChangeEffect.of((_state, focusing) => setFocus.of(focusing)),
    current,
    blockPreview,
    inlinePreview,
    pairing,
    unpair,
    autocompletion({ override: [mathCompletions], icons: false, activateOnTyping: true }),
  ];
}
