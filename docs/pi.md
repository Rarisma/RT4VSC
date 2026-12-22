# Pi

The [Pi](https://pi.dev) coding agent's chat, in VS Code's secondary sidebar (drag the π icon there if VS Code puts it elsewhere). It runs `pi --mode rpc` in your workspace folder, so it uses your Pi models, settings, extensions, skills and prompt templates. Pi must be installed where VS Code's extensions run: on the remote machine when you use Remote-SSH.

- **Sessions persist.** Opening the chat continues the last session for the folder. The history button resumes an older one, + starts a new one, and the ⋯ menu names, compacts, exports or restarts.
- **Streaming answers** with markdown and highlighted code. Thinking is collapsed under a one-line summary. File paths in answers are clickable.
- **Tool calls as cards.** Reads, searches and commands show a one-line summary and open for their output, and bash output streams live. Edits show the diff with line numbers. Each edit has buttons to open the diff in VS Code's diff editor, or revert it. "Review Changed Files" lists everything Pi changed since your last message.
- **Composer.** Type `@` to mention a workspace file or `/` for Pi's commands, skills and prompt templates. Paste or drop images. ↑ recalls earlier prompts. While Pi works, Enter steers it (read after its current step), ⌥Enter queues a message for when it's done, and Esc stops it. Queued messages show above the box and can be taken back.
- **Model and thinking level** pickers below the box. The meter shows how full the context is and what the session cost; click it to compact.
- **Editor → chat:** select code and press ⌘⌥L (Ctrl+Alt+L), or right-click → *Pi: Add Selection to Chat*, to paste it with its file and line numbers. *Pi: Add File to Chat* is in the explorer and tab menus.
- **Pi extensions** work. Their questions (select, confirm, input) appear above the box, their status text below it, and their widgets above the box.
- When a long run finishes while the chat is hidden or VS Code isn't focused, you get a notification, and a spinner shows in the status bar while Pi works out of sight.

| Setting | Default | |
|---|---|---|
| `rt4vsc.pi.command` | `pi` | The `pi` executable |
| `rt4vsc.pi.args` | `[]` | Extra arguments, e.g. `["--model", "anthropic/claude-opus-5-5"]` |
| `rt4vsc.pi.cwd` | first workspace folder | Folder Pi works in |
| `rt4vsc.pi.env` | `{}` | Extra environment variables |
| `rt4vsc.pi.resumeLastSession` | `true` | Continue the folder's last session when the chat opens |
| `rt4vsc.pi.notifyWhenDone` | `true` | Notify when a long run finishes out of sight |
| `rt4vsc.pi.showExtensionNotifications` | `false` | Show extensions' info notifications as VS Code notifications |

The chat is off in Restricted Mode: Pi loads extensions, skills and instructions from the folder it runs in, so it starts only once you trust the workspace. `rt4vsc.pi.command` can only be set in your user or remote settings, never by a folder.
