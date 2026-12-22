// The webview half of the private add-on (see src/obsidian/addon.ts). Resolved by esbuild.mjs:
// private/webview/index.ts if that folder exists, else an empty module.
declare module 'rt4vsc-private/webview' {
  interface WebviewAddonHost {
    /** Message types must start with "addon:". */
    post(msg: { type: `addon:${string}`; [key: string]: unknown }): void;
    addWord(word: string): void;
    getState(): Record<string, unknown>;
    setState(patch: Record<string, unknown>): void;
  }
  interface WebviewAddon {
    extension: import('@codemirror/state').Extension;
    /** A message whose type starts with "addon:" from the extension host. */
    onMessage(view: import('@codemirror/view').EditorView, msg: { type: string; [key: string]: any }): void;
  }
  const addon: ((host: WebviewAddonHost) => WebviewAddon) | undefined;
  export default addon;
}
