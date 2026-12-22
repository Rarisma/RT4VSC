// Unsaved-edit safety for the Obsidian editor. Typing happens in the webview (which runs on the
// local machine) and reaches the document only when the extension host applies it. Under
// Remote-SSH the extension host can die while the webview lives on, so edits are kept in webview
// state (stored locally by VS Code) until the host confirms them, and restored after a reload.

/** What the webview keeps while some of its text hasn't been confirmed by the extension host. */
export interface Draft {
  /** The note's text in the editor. */
  text: string;
  /** Hash of the last text the host confirmed; the draft's edits were made on top of it. */
  base: string;
  /** When the draft was last written (ms since epoch). */
  at: number;
}

/** What to do with a saved draft when the host sends the note's text. */
export type Recovery =
  | { kind: 'none' }
  /** The note is as the draft left it before the lost edits: put them back. */
  | { kind: 'restore'; text: string }
  /** The note changed since; don't overwrite it, hand the draft over for the user to merge. */
  | { kind: 'conflict'; text: string };

/** FNV-1a, 32-bit: enough to tell whether the note still matches the draft's base. */
export function hashText(s: string): string {
  let h = 0x811c9dc5;
  for (let i = 0; i < s.length; i++) {
    h ^= s.charCodeAt(i);
    h = Math.imul(h, 0x01000193);
  }
  return (h >>> 0).toString(16) + ':' + s.length;
}

export function isDraft(x: unknown): x is Draft {
  const d = x as Draft;
  return !!d && typeof d.text === 'string' && typeof d.base === 'string' && typeof d.at === 'number';
}

export function recover(draft: unknown, hostText: string): Recovery {
  if (!isDraft(draft) || draft.text === hostText) return { kind: 'none' };
  if (draft.base === hashText(hostText)) return { kind: 'restore', text: draft.text };
  return { kind: 'conflict', text: draft.text };
}

/** Edits sent to the host and not yet confirmed, oldest first. */
export class Unconfirmed<T> {
  private readonly sent = new Map<number, { at: number; after: T }>();
  private next = 1;

  /** Records an edit batch; `after` is the editor's text once it's applied. Returns its number. */
  add(after: T, now: number): number {
    const seq = this.next++;
    this.sent.set(seq, { at: now, after });
    return seq;
  }

  /** The host applied `seq` (and, as edits apply in order, everything before it). Returns the
   * text as of that edit, or undefined for an unknown/duplicate ack. */
  confirm(seq: number): T | undefined {
    const hit = this.sent.get(seq);
    if (!hit) return undefined;
    for (const k of [...this.sent.keys()]) if (k <= seq) this.sent.delete(k);
    return hit.after;
  }

  /** Forget everything (the host replaced the text wholesale). */
  clear(): void {
    this.sent.clear();
  }

  get size(): number {
    return this.sent.size;
  }

  /** How long the oldest unconfirmed edit has waited, in ms (0 if none). */
  oldestAge(now: number): number {
    for (const v of this.sent.values()) return now - v.at;
    return 0;
  }
}
