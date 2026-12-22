# RT4VSC

RT4VSC (Rarisma Tweaks for Visual Studio Code) adds six things to VS Code: an Obsidian-style markdown editor, a Zotero library, a PDF viewer, Uno Platform and Avalonia XAML support, tmux sessions in the status bar, and a chat for the Pi coding agent. Each works without the others, and [can be turned off](#turning-features-off).

| | |
|---|---|
| **[Markdown](docs/markdown.md)** | Notes in an Obsidian vault, or any folder you choose, open formatted and you type straight into them. Wikilinks, callouts, math, Mermaid and table editing, with spell checking, find and replace, word counts, and export to Word, LaTeX or PDF. |
| **[Zotero](docs/zotero.md)** | Your library in the sidebar, through Zotero's web API. Read PDFs, add papers by DOI or arXiv ID, copy BibTeX and citations. The Zotero app isn't needed. |
| **[PDF viewer](docs/pdf.md)** | Zooms to the text and hides the margins, shows the reading time left, reopens where you stopped, and reloads when LaTeX rebuilds the file. |
| **[XAML](docs/xaml/README.md)** | Completion, diagnostics, navigation, rename and formatting for Uno Platform `.xaml` and Avalonia `.axaml`, including Uno's platform-conditional prefixes. |
| **[tmux](docs/tmux.md)** | How many sessions are running, in the status bar. Click to attach in a terminal. |
| **[Pi](docs/pi.md)** | The [Pi](https://pi.dev) coding agent in the secondary sidebar, with diffs and revert for every edit it makes. |

Web links from all of these open in VS Code's own browser beside your work ([settings](docs/browser.md)).

## Install

Search for **RT4VSC** in the Extensions view, or download the `.vsix` from [Releases](https://github.com/Rarisma/RT4VSC/releases) and run:

```sh
code --install-extension rt4vsc-<version>.vsix
```

It needs VS Code 1.106 or later. It is used on macOS and Linux, including over Remote-SSH. Windows is untested.

**Get Started with RT4VSC** opens after installing; **RT4VSC: Get Started** in the command palette brings it back.

## Optional programs

RT4VSC doesn't include these. **RT4VSC: Check Setup** shows which ones you have, and types the install command for a missing one into a terminal for you to run.

| Program | Needed for |
|---|---|
| [Pandoc](https://pandoc.org) | Exporting notes to Word, OpenDocument and LaTeX |
| A LaTeX engine or [Typst](https://typst.app) | Exporting notes to PDF |
| [.NET 8 or later](https://dotnet.microsoft.com/download) | XAML completion, diagnostics and navigation (highlighting works without it) |
| tmux | The tmux session count |
| Pi | The Pi chat |

## Turning features off

Search for `rt4vsc enabled` in Settings, untick what you don't want, and reload the window when asked. To turn something off in one project only, use the Workspace tab.

| Setting | Turns off |
|---|---|
| `rt4vsc.markdown.enabled` | The markdown editor. Notes open in VS Code's text editor. |
| `rt4vsc.zotero.enabled` | The Zotero sidebar |
| `rt4vsc.pdf.enabled` | The PDF viewer. Zotero papers open in whichever editor you use for PDFs. |
| `rt4vsc.xaml.enabled` | The XAML language server and new-file commands |
| `rt4vsc.tmux.enabled` | The tmux session count |
| `rt4vsc.pi.enabled` | The Pi chat |
| `rt4vsc.browser.enabled` | Opening links in VS Code's browser. They open in the system browser. |

A feature that's off isn't started, and its views, commands, menu items and keyboard shortcuts are hidden. VS Code has no way to hide three things:

- "Reopen Editor With…" still lists the markdown editor and PDF viewer. Choosing the first opens the text editor; choosing the second says it's turned off.
- `.xaml` and `.axaml` files keep their syntax colouring. To use VS Code's XML colouring, set `"files.associations": { "*.xaml": "xml", "*.axaml": "xml" }`.
- Explorer file nesting stays on until you set `explorer.fileNesting.enabled` to `false`.

## What it changes in VS Code

- `.md` files inside a folder that contains `.obsidian/` open in the markdown editor. Other markdown is left alone. Set `rt4vsc.markdown.openByDefault` to `false` to keep the text editor everywhere; Cmd+E (Ctrl+E) switches one note.
- Explorer file nesting is turned on, so `Page.xaml.cs` folds under `Page.xaml`. VS Code's default nesting patterns then apply to other files too. Set `explorer.fileNesting.enabled` to `false` to turn it off.
- It doesn't become your default PDF viewer. Right-click a PDF and choose **Open in PDF Viewer**.

## Privacy and security

RT4VSC collects nothing and has no telemetry. It contacts:

- `api.zotero.org` and Zotero's file storage, once you connect Zotero. The API key is kept in VS Code's secret storage and sent only to `api.zotero.org`.
- `doi.org` and `arxiv.org`, when you add a paper.
- The hosts of any web images in the notes you open and in Pi's replies.

Pi talks to the model providers you set up in Pi.

In [Restricted Mode](https://code.visualstudio.com/docs/editor/workspace-trust) Pi and the XAML server stay off: Pi can run code from the open folder, and the XAML server reads its project files. A folder's own settings can never choose which `tmux`, `pi` or `pandoc` program runs. To report a vulnerability, see [SECURITY.md](SECURITY.md).

## Contributing

Bugs and requests go to [Issues](https://github.com/Rarisma/RT4VSC/issues). [CONTRIBUTING.md](CONTRIBUTING.md) covers building and testing.

## License

[MIT](LICENSE). The extension also contains third-party software under other licences, listed in the `THIRD-PARTY-NOTICES.txt` that ships with it.

RT4VSC is a community project. It isn't affiliated with or endorsed by Obsidian, Zotero, Uno Platform, AvaloniaUI, Pi or Microsoft.
