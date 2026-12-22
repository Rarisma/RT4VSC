# Changelog

## 1.0.1

- **Markdown**: on Windows, exporting a note no longer passes the folder of each embedded image to Pandoc twice.
- Updated the bundled libraries, including the PDF renderer (PDF.js 6.5), the Markdown parser, code highlighting and the XAML language client and server.

## 1.0.0

First public release.

- **Markdown**: Live Preview editor for notes in Obsidian vaults and notes folders, with spell checking, find and replace, table editing, folding, word counts, and export through Pandoc.
- **Zotero**: browse, search, read, add, cite and remove items through the Zotero web API.
- **PDF viewer**: opens zoomed to the text, with find, links, reading time and remembered positions.
- **XAML**: language support for Uno Platform and Avalonia. Its earlier history is in [docs/xaml/CHANGELOG.md](docs/xaml/CHANGELOG.md).
- **tmux**: running sessions in the status bar.
- **Pi**: the Pi coding agent's chat in the secondary sidebar.
- **Browser**: web links open in VS Code's integrated browser, where it has one.
- Every feature has an `enabled` setting that turns it off completely.
