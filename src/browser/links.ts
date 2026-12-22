// Where a link opens (kept free of the vscode module so it can be unit tested).

export type LinkTarget = 'beside' | 'active' | 'external' | 'blocked';

/** Non-web links handed to the system. Notes, papers and Zotero items can come from anyone, and
 * other schemes (file:, vscode:, Windows' ms-*: handlers) can start programs from a single click. */
const SYSTEM_SCHEMES = new Set(['mailto', 'tel', 'zotero', 'obsidian']);

/** Web pages follow the `rt4vsc.browser.openLinks` setting; mailto: and a few others go to the OS. */
export function linkTarget(url: string, setting: string | undefined): LinkTarget {
  if (/^https?:\/\//i.test(url)) return setting === 'active' || setting === 'external' ? setting : 'beside';
  const scheme = /^([a-z][a-z0-9+.-]*):/i.exec(url)?.[1].toLowerCase();
  return scheme && SYSTEM_SCHEMES.has(scheme) ? 'external' : 'blocked';
}
