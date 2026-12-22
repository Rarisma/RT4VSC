# Markdown (RT4VSC)

Any `.md` file inside a vault (a folder containing `.obsidian/`, so existing Obsidian vaults work as they are) opens in a Live Preview editor. Notes look formatted and you type straight into them; the markdown shows only on the line or element the cursor is in. It's light or dark to match VS Code. Other markdown opens in VS Code's usual editor, and nothing else needs to be installed.

In the editor picker ("Reopen Editor With…") it's called **Markdown (RT4VSC)**, and its commands are under "Markdown (RT4VSC)" in the command palette. Settings are `rt4vsc.markdown.*`.

- Edits go to the file like any VS Code edit. Cmd+S saves, Cmd+Z undoes, and the tab shows unsaved changes. Changes made elsewhere (Obsidian, another editor) appear live.
- **Cmd+E** (Ctrl+E), or the `</>` button, switches to VS Code's plain text editor and back, keeping your place. "Reopen Editor With…" works too.
- Clicking `[[links]]` opens the note in the same tab, and Cmd/Ctrl-click opens a new tab. Back and forward are the arrows, Cmd+Alt+←/→, or the mouse side buttons. To edit a link, put the cursor next to it with the arrow keys.
- Hovering a link previews the note. Clicking a link to a note that doesn't exist creates it at the vault root.
- Callouts, math blocks, embeds, Mermaid diagrams and Properties appear rendered, and clicking one opens its source. Checkboxes tick with a click. Cmd+B and Cmd+I toggle bold and italic.
- Renders: `[[link|alias]]`, `[[note#heading]]`, `![[image.png|300]]`, `![[note]]` / `![[note#section]]` / `![[note#^block]]` embeds, callouts (including foldable ones), `==highlights==`, `%%comments%%`, `#tags`, front-matter as Properties, tables, KaTeX math, Mermaid and highlighted code.
- Spell checking underlines misspelled words in prose, skipping code, links, tags, math, acronyms, Greek symbols and front matter. By default it accepts British and American spellings both (colour and color), plus a bundled list of machine-learning, statistics and academic vocabulary (`media/obsidian/dict/technical.txt`), possessives of known words, and hyphenated prefixes like `pre-` and `co-`. Right-click a word for suggestions, "Add to dictionary" or "Ignore". VS Code turns off the browser's own checker in this kind of view, so this uses bundled Hunspell dictionaries.
- Folding: hover a heading or a list item with children and click the arrow in the left margin to collapse it behind a **…** (click that to expand). Cmd+Alt+[ / ] fold and unfold at the cursor. Folds are remembered per note.
- Math: `$…$`, `$$…$$`, `\(…\)` and `\[…\]` render with KaTeX. While the cursor is in math you see a live rendered preview (under a `$$` block, above inline math), `\` completes LaTeX commands (`\frac`, `\mathbb`, `\hat`, Greek letters, `aligned`/`cases`/matrices; Tab moves between the `{}` fields), `$` and `{` auto-close, and typing `$` inside an empty `$$` pair makes a display block.
- Unsaved-edit protection: typing happens in the view and is sent to the file in the background. If VS Code stops confirming those edits (for example the Remote-SSH connection dropped), a red **Not saved** banner appears; the text is kept in the view's own storage on your machine and put back when the window reloads. If the note changed in the meantime, the unsaved version opens beside it instead, with a Compare button.
- Right-click for **Insert** (table, checklist, bulleted/numbered list, quote, callout, code block, math block, divider, internal/external link) and **Format** (bold, italic, strikethrough, highlight, code). List items apply to every selected line. The same actions are in the command palette under "Markdown (RT4VSC)".
- Drag either edge of the page to change its width, and double-click an edge to reset it.
- **Ribbon**: formatting controls in the note's header row, in place of the title: a paragraph style picker (Normal, Heading 1 to 6), bold, italic, strikethrough, highlight, inline code, bulleted, numbered and task lists, quote, external and internal links, and a **+** menu for table, callout, code block, math block and divider. The **⋯** button at the right holds Fix All Spelling, Remove Double Spaces and Export. Buttons light up for the formatting at the cursor. "Toggle Formatting Ribbon" hides it.
- **Tables**: click a cell to edit it where it is; the rest of the table stays formatted. Tab and Shift+Tab move between cells, Enter moves down, the arrow keys move up and down, and Tab or Enter past the end adds a row; Escape or a click elsewhere finishes. A `|` you type is saved as `\|` so it stays in the cell. Right-click a cell to insert or delete rows and columns, align a column, or edit the table's markdown. In the markdown (cursor in the table), Tab and Shift+Tab move between cells and Enter moves down a row, adding rows at the end, and each move lines the pipes up; Enter on an empty last row leaves the table. **Insert → Table…** (the ribbon's **+** or right-click) shows a grid to pick the size.
- **Find and replace**: Cmd+F (Ctrl+F) opens a find box at the top right; Cmd+Opt+F (Ctrl+H) opens it with Replace. It searches the whole note's markdown, so it finds text off screen and inside links, tables and math, shows "3 of 12", and jumps to the first match after the cursor as you type. Enter and Shift+Enter (or Cmd+G and Shift+Cmd+G) step through matches, opening folds and showing the markdown of the line you land on. Toggles for match case (Opt+C), whole word (Opt+W), regular expressions (Opt+R, with `$1` in the replacement) and find in selection (Opt+L). In the Replace box, Enter replaces the current match and Cmd+Enter replaces all of them in one edit, so one Cmd+Z undoes it. Replace All also changes matches in hidden parts, such as a link's URL or a `[[wikilink]]` target. The ⋯ menu has Find and replace too.
- **Lists**: Tab nests a list item one level under the item above it, taking its sub-items along, and does nothing when there is no item above to nest under. Shift+Tab moves it back out. Both work on every selected item.
- **Word count** in the status bar: the whole note, the section the cursor is in (`§`), and the selection when there is one ("45 of 1,234 words (§ 312)"). Front matter, code, math, comments, link targets and markup don't count. Click it for every section's count, and pick one to jump there. Plain markdown text editors get the same counts.
- **Line numbers** of the markdown source in the left margin: `rt4vsc.markdown.lineNumbers`, or "Toggle Line Numbers".
- **Fix All Spelling…** (right-click, the ribbon, or the command palette) lists every misspelled word with its first suggestion and how often it occurs, all ticked. Untick any to keep, press Enter, and the rest are fixed in one edit.
- **Autocorrect**: common typos are fixed when you finish the word (teh → the, dont → don't, i → I), keeping your capitalisation. Backspace straight after puts your word back. Add your own in `rt4vsc.markdown.autocorrect.words`. A second space between words in prose isn't typed, and "Remove Double Spaces" removes existing ones (in the selection, or the whole note). Code, math, links, tags, tables and front matter are left alone. With double spaces blocked, end a line with `\` for a markdown line break.
- **Export Note…** to Word, OpenDocument, LaTeX or PDF through Pandoc (see below).
- Not included: a separate reading view, graph view, canvas, backlinks and community plugins.

| Setting | Default | |
|---|---|---|
| `rt4vsc.markdown.openByDefault` | `true` | Open vault notes in Markdown (RT4VSC) instead of the text editor |
| `rt4vsc.markdown.readableLineLength` | `true` | Limit the page width (off: use the whole tab) |
| `rt4vsc.markdown.lineWidth` | `700` | Page width in pixels. Dragging the page edges sets this |
| `rt4vsc.markdown.fontSize` | `16` | Note font size in pixels |
| `rt4vsc.markdown.spellcheck` | `en` | `en` (British or American spellings), `en-GB`, `en-US` or `off` |
| `rt4vsc.markdown.spellcheckWords` | `[]` | Words added with "Add to dictionary" |
| `rt4vsc.markdown.ribbon` | `true` | Show the formatting ribbon |
| `rt4vsc.markdown.lineNumbers` | `false` | Show line numbers |
| `rt4vsc.markdown.wordCount` | `true` | Show the word count in the status bar |
| `rt4vsc.markdown.autocorrect.enabled` | `true` | Fix common typos as you type |
| `rt4vsc.markdown.autocorrect.words` | `{}` | Your own corrections, e.g. `{"kuberentes": "kubernetes"}` |
| `rt4vsc.markdown.autocorrect.doubleSpaces` | `true` | Don't let a second space be typed between words |
| `rt4vsc.markdown.export.pandocPath` | `""` | Pandoc to use; empty finds it on PATH or in Homebrew |
| `rt4vsc.markdown.export.pdfEngine` | `""` | PDF engine; empty uses the first installed of xelatex, lualatex, tectonic, pdflatex, typst |
| `rt4vsc.markdown.export.pandocArgs` | `[]` | Extra Pandoc arguments, e.g. `["--reference-doc=template.docx"]` or `["--toc"]` |

## Export

**Export Note…** (command palette, the ribbon, the editor's title bar `⋯` menu, or right-click a `.md` file in the explorer) makes a Word, OpenDocument, LaTeX or PDF file with [Pandoc](https://pandoc.org), which has to be installed (`brew install pandoc`). PDF also needs a LaTeX install (`brew install --cask mactex-no-gui`, or the smaller `brew install tectonic`) or Typst (`brew install typst`). Obsidian syntax is converted first: `[[links]]` become their text, `![[image.png|300]]` becomes a 300-pixel-wide image, `![[note]]` and `![[note#section]]` are inlined, callouts become quotes with a bold title, `==highlights==` stay highlighted, and `%%comments%%` are dropped. Front matter (`title`, `author`, `date`) becomes the document's title block, and a `bibliography:` there turns on citations (`[@key]`). Unresolved links and embeds are listed in the "RT4VSC Export" output.
