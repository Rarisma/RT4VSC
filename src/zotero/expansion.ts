// Expanded/collapsed state of the Zotero library tree, persisted across window reloads.

/** Minimal storage interface (vscode.Memento satisfies it), so this is testable without VS Code. */
export interface StateStore {
  get<T>(key: string): T | undefined;
  update(key: string, value: unknown): Thenable<void>;
}

/** Which folders and papers the user left open or closed, kept across window reloads. VS Code only
 * remembers this for the session, so every reload used to collapse the whole library. */
export class ExpansionMemory {
  static readonly KEY = 'zotero.expanded';
  /** Enough for any real library; the oldest entries go first past this. */
  static readonly MAX = 1000;
  private readonly state: Map<string, boolean>;

  constructor(private readonly store: StateStore) {
    const saved = store.get<[string, boolean][]>(ExpansionMemory.KEY);
    this.state = new Map(Array.isArray(saved) ? saved : []);
  }

  /** Saved state, or the default when the user never toggled it. */
  isExpanded(id: string, byDefault: boolean): boolean {
    return this.state.get(id) ?? byDefault;
  }

  set(id: string, expanded: boolean): void {
    this.state.delete(id); // re-insert so it counts as most recent
    this.state.set(id, expanded);
    while (this.state.size > ExpansionMemory.MAX) this.state.delete(this.state.keys().next().value as string);
    void this.store.update(ExpansionMemory.KEY, [...this.state]);
  }
}
