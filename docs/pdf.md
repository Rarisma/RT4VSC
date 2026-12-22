# PDF viewer

A PDF viewer built on [pdf.js](https://mozilla.github.io/pdf.js/). Zotero papers open in it. For any other PDF, right-click it in the explorer and choose **Open in PDF Viewer**, or use **Reopen Editor With…** on an open PDF. It doesn't replace your default PDF viewer.

- **Fits the text, not the paper.** When a PDF opens, the viewer renders a few pages small and finds where the ink is. It then zooms so the text block fills the pane and lets the white margins hang off the sides. One-off marks like the arXiv stamp down page 1's margin are ignored. It refits when the pane resizes, until you zoom by hand.
- **Controls in the title bar**, not in menus: zoom out, zoom in, fit content width, fit page, previous/next page, find and rotate. The **⋯** menu has fit page width, actual size, go to page, first/last page, rotate counter-clockwise and reopen with another viewer.
- **Keys:** ⌘= / ⌘- zoom, ⌘0 fits the content width again, PageUp/PageDown move a page, ⌘F finds (Enter / ⇧Enter or ⌘G / ⇧⌘G step through matches), ⌃G goes to a page. Pinch or ⌘-scroll zooms around the pointer. On Windows and Linux, use Ctrl for ⌘ and F3 for ⌘G.
- **Text is selectable** and copies normally. Links work: URLs open in VS Code's browser beside the paper (see [Browser](browser.md)), and citations and cross-references jump within the paper.
- **Reading time** in the status bar: `4 / 12 (18 min left)`. It counts the words on each page and stops at the References heading, so a long reference list or appendix doesn't inflate it. The tooltip has the zoom and the whole paper's time and word count. Scans without a text layer get the page counter only. Click it to go to a page.
- Each file remembers its page, zoom and rotation, so a paper reopens where you left it. When the file changes on disk (say LaTeX rebuilt it), the viewer reloads and keeps your place.
- The paper stays white; the background around it follows your theme.
- It works over Remote-SSH. The extension reads the file where it lives and sends it to the viewer.

## Settings

| Setting | Default | |
|---|---|---|
| `rt4vsc.pdf.showReadingStatus` | `true` | Show the page and reading time left in the status bar |
| `rt4vsc.pdf.readingSpeed` | `200` | Words a minute for the estimate |
