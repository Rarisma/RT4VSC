# Browser

Makes VS Code's integrated browser the place web links go, so opening a paper's link doesn't switch you to another app.

- **Links open beside what you're reading:** web links in markdown notes, the PDF viewer, Zotero (**Open URL**, **Open in Zotero Web**, linked URLs) and Pi chat. Later links reuse that side. `mailto:`, `tel:`, `zotero:` and `obsidian:` links go to the system. Other kinds (`file:`, `vscode:` and so on) aren't opened, because notes and PDFs can come from anyone; you can copy the address instead.
- **New Browser Tab** from anywhere: ⌃⌘T (Ctrl+Alt+Shift+T elsewhere) opens a browser tab with the address bar ready. Inside a browser tab VS Code's own ⌘T, ⌘L (address bar), ⌘R (reload), ⌘[ (back) and ⌘D (favourite) work as in a browser.
- A browser tab's title bar gets **New Tab** (+) and **Open Page in System Browser** buttons.

| Setting | Default | |
|---|---|---|
| `rt4vsc.browser.openLinks` | `beside` | `beside` (browser in the group beside), `active` (browser in the current group) or `external` (system browser) |
