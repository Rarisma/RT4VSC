// Vault discovery and Obsidian-style link resolution. Pure Node (no vscode import) so the unit
// tests can load it directly.
import * as fs from 'fs';
import * as path from 'path';

export const IMAGE_EXT = new Set(['png', 'jpg', 'jpeg', 'gif', 'bmp', 'svg', 'webp', 'avif']);
export const AUDIO_EXT = new Set(['mp3', 'wav', 'm4a', 'ogg', '3gp', 'flac', 'webm']);
export const VIDEO_EXT = new Set(['mp4', 'webm', 'ogv', 'mov', 'mkv']);

export const extOf = (file: string): string => path.extname(file).slice(1).toLowerCase();
export const isMarkdownFile = (file: string): boolean => extOf(file) === 'md';
export const noteName = (file: string): string => path.basename(file).replace(/\.md$/i, '');

/** The nearest ancestor folder containing `.obsidian/`, or undefined when the file isn't in a vault. */
export function findVaultRoot(file: string, isDir: (p: string) => boolean = defaultIsDir): string | undefined {
  let dir = path.dirname(path.resolve(file));
  for (;;) {
    if (isDir(path.join(dir, '.obsidian'))) return dir;
    const parent = path.dirname(dir);
    if (parent === dir) return undefined;
    dir = parent;
  }
}

function defaultIsDir(p: string): boolean {
  try {
    return fs.statSync(p).isDirectory();
  } catch {
    return false;
  }
}

/** Folders Obsidian never indexes, plus a few that would only slow the walk down. */
const SKIP_DIRS = new Set(['node_modules']);

export class Vault {
  private files: string[] | undefined;

  constructor(
    readonly root: string,
    private readonly listFiles: (root: string) => string[] = walk,
  ) {}

  /** Absolute paths of every file in the vault (dot-folders excluded, as Obsidian does). */
  all(): string[] {
    return (this.files ??= this.listFiles(this.root));
  }

  invalidate(): void {
    this.files = undefined;
  }

  contains(file: string): boolean {
    const rel = path.relative(this.root, file);
    return !!rel && !rel.startsWith('..') && !path.isAbsolute(rel);
  }

  /**
   * Resolves a link path the way Obsidian does: an exact vault-relative path first, then a path
   * relative to the linking note, then any file whose path ends with the link (shortest path
   * wins, ties go to the linking note's folder). A link with no extension means a `.md` note.
   * An empty link (`[[#Heading]]`) is the linking note itself.
   */
  resolve(link: string, from: string): string | undefined {
    let target = link.trim().replace(/\\/g, '/');
    if (!target) return from;
    try {
      target = decodeURI(target);
    } catch {
      /* keep as typed */
    }
    target = target.replace(/^\/+/, '');
    const wanted = [target];
    if (!path.extname(target) || !this.hasKnownExt(target)) wanted.unshift(`${target}.md`);

    const files = this.all();
    const byRel = new Map<string, string>();
    for (const f of files) byRel.set(this.rel(f).toLowerCase(), f);

    for (const w of wanted) {
      const hit = byRel.get(w.toLowerCase());
      if (hit) return hit;
    }
    // Relative to the linking note (./x, ../x, or markdown-style links).
    for (const w of wanted) {
      const abs = path.resolve(path.dirname(from), w);
      const hit = byRel.get(this.rel(abs).toLowerCase());
      if (hit) return hit;
    }
    // By name / path suffix anywhere in the vault.
    const fromDir = path.dirname(from);
    for (const w of wanted) {
      const suffix = `/${w.toLowerCase()}`;
      const matches = files.filter((f) => `/${this.rel(f).toLowerCase()}`.endsWith(suffix));
      if (matches.length === 0) continue;
      matches.sort((a, b) => {
        const sameA = path.dirname(a) === fromDir ? 0 : 1;
        const sameB = path.dirname(b) === fromDir ? 0 : 1;
        return sameA - sameB || a.length - b.length || a.localeCompare(b);
      });
      return matches[0];
    }
    return undefined;
  }

  /** Where Obsidian would create a note for an unresolved `[[link]]`: the vault root. */
  newNotePath(link: string): string {
    const clean = link.replace(/\\/g, '/').replace(/^\/+/, '').replace(/[:*?"<>|]/g, '');
    return path.join(this.root, /\.md$/i.test(clean) ? clean : `${clean}.md`);
  }

  private rel(file: string): string {
    return path.relative(this.root, file).split(path.sep).join('/');
  }

  private hasKnownExt(p: string): boolean {
    const e = extOf(p);
    return e === 'md' || e === 'pdf' || e === 'canvas' || IMAGE_EXT.has(e) || AUDIO_EXT.has(e) || VIDEO_EXT.has(e);
  }
}

function walk(root: string): string[] {
  const out: string[] = [];
  const visit = (dir: string, depth: number) => {
    if (depth > 32) return;
    let entries: fs.Dirent[];
    try {
      entries = fs.readdirSync(dir, { withFileTypes: true });
    } catch {
      return;
    }
    for (const e of entries) {
      if (e.name.startsWith('.')) continue;
      const full = path.join(dir, e.name);
      if (e.isDirectory()) {
        if (!SKIP_DIRS.has(e.name)) visit(full, depth + 1);
      } else if (e.isFile()) {
        out.push(full);
      }
    }
  };
  visit(root, 0);
  return out;
}
