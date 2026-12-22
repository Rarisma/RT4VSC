# Zotero

Your Zotero library in the VS Code sidebar, through the Zotero web API. The Zotero desktop app doesn't need to be installed.

- **Browse**: collections and sub-collections, "All Items", and search by title, creator or year. Hover an item for its authors, venue, DOI and abstract.
- **Read**: click a paper to open its PDF. The file is downloaded once into VS Code's extension storage and opens in the [PDF viewer](pdf.md).
- **Add**: the **+** button takes a DOI, an arXiv ID, or a doi.org / arxiv.org link. arXiv papers get their PDF attached automatically. The file button adds a local PDF, optionally with a DOI so it gets full metadata. Right-click a paper and choose **Attach PDF File…** to give it a PDF. Anything added while a collection is selected goes into that collection.
- **Folders stay how you left them**: expanded and collapsed collections and papers are remembered across window reloads.
- **Remove**: the trash icon moves the item to the Zotero trash (you can restore it). Inside a collection, right-click and choose **Remove from Collection** to take it out of that collection only. Multi-select works for both.
- **Cite**: right-click and choose **Copy BibTeX** or **Copy Citation**. The citation style is set by `rt4vsc.zotero.citationStyle`.

## Setup

1. Create an API key at <https://www.zotero.org/settings/keys/new>. Tick **Allow library access** and **Allow write access**. File access comes with library access.
2. Click the **Z** icon in the activity bar, then **Set API Key**. The key is kept in VS Code's secret storage on that machine.

PDFs only show up if the Zotero desktop app (on whichever machine you add papers from) syncs files to **Zotero storage**, which is the default. Files synced through WebDAV and "linked files" never reach zotero.org, so this extension can't open them.

## Settings

| Setting | Default | |
|---|---|---|
| `rt4vsc.zotero.groupId` | `""` | Browse a group library instead of your personal library |
| `rt4vsc.zotero.sort` | `dateAdded` | `dateAdded`, `dateModified`, `title`, `creator` or `date` |
| `rt4vsc.zotero.citationStyle` | `apa` | Any CSL style ID, e.g. `ieee`, `nature`, `chicago-author-date` |
| `rt4vsc.zotero.attachArxivPdf` | `true` | Download and attach the PDF when adding an arXiv paper |
