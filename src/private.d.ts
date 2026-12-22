// Resolved by esbuild.mjs: private/host/index.ts if that folder exists, else an empty module.
declare module 'rt4vsc-private/host' {
  const addon: import('./obsidian/addon').Addon | undefined;
  export default addon;
}
