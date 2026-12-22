# tmux

When tmux sessions are running on the machine VS Code's extensions run on (the remote host, over Remote-SSH), the status bar shows `⧉ 2`. With no sessions, or no tmux, it's hidden. Hover to list the sessions with their window count, the program running and how long ago each started.

Clicking it lists the sessions. Pick one to attach in a VS Code terminal, or focus the terminal you already attached. The trash button kills a session after asking, and "New session…" starts one. Closing the terminal only detaches, so whatever's running keeps going.

| Setting | Default | |
|---|---|---|
| `rt4vsc.tmux.enabled` | `true` | Turn the feature on or off (reload the window after changing it) |
| `rt4vsc.tmux.refreshSeconds` | `5` | How often to check while the window is focused |
| `rt4vsc.tmux.path` | `tmux` | tmux executable |
