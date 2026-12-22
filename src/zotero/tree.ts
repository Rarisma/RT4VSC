import * as vscode from 'vscode';
import type { ZoteroClient, ZoteroCollection, ZoteroItem } from './api';
import { ExpansionMemory, type StateStore } from './expansion';

export type Node = AllItemsNode | CollectionNode | ItemNode | AttachmentNode | MessageNode;

export class AllItemsNode {
  readonly kind = 'all';
}
export class CollectionNode {
  readonly kind = 'collection';
  constructor(readonly collection: ZoteroCollection) {}
}
export class ItemNode {
  readonly kind = 'item';
  /** `collectionKey` is set when the item is shown inside a collection. */
  constructor(readonly item: ZoteroItem, readonly collectionKey?: string) {}
}
export class AttachmentNode {
  readonly kind = 'attachment';
  constructor(readonly item: ZoteroItem, readonly parent?: ZoteroItem) {}
}
export class MessageNode {
  readonly kind = 'message';
  constructor(readonly text: string, readonly icon = 'info') {}
}

export function isPdf(item: ZoteroItem): boolean {
  const d = item.data;
  return d.itemType === 'attachment' && (d.contentType === 'application/pdf' || /\.pdf$/i.test(d.filename ?? ''));
}

export function authorsShort(item: ZoteroItem): string {
  if (item.meta.creatorSummary) return item.meta.creatorSummary;
  const cs = item.data.creators ?? [];
  const names = cs.map((c) => c.lastName || c.name || '').filter(Boolean);
  if (names.length === 0) return '';
  if (names.length === 1) return names[0];
  if (names.length === 2) return `${names[0]} and ${names[1]}`;
  return `${names[0]} et al.`;
}

const TYPE_ICONS: Record<string, string> = {
  book: 'book',
  bookSection: 'book',
  thesis: 'mortar-board',
  conferencePaper: 'organization',
  preprint: 'beaker',
  webpage: 'globe',
  attachment: 'file-pdf',
};

/** The id VS Code tracks a node's tree item by (also the key its expanded state is saved under). */
export function nodeId(node: Node): string | undefined {
  switch (node.kind) {
    case 'all':
      return 'all';
    case 'collection':
      return `col:${node.collection.key}`;
    case 'item':
      return `item:${node.collectionKey ?? '*'}:${node.item.key}`;
    default:
      return undefined;
  }
}

/** In-memory cache of the remote library plus the TreeDataProvider over it. */
export class LibraryTree implements vscode.TreeDataProvider<Node> {
  private readonly changed = new vscode.EventEmitter<Node | undefined>();
  readonly onDidChangeTreeData = this.changed.event;

  client: ZoteroClient | undefined;
  search: string | undefined;

  private collections: Promise<ZoteroCollection[]> | undefined;
  private items = new Map<string, Promise<ZoteroItem[]>>();
  private kids = new Map<string, Promise<ZoteroItem[]>>();

  private memory: ExpansionMemory | undefined;

  constructor(private readonly sort: () => string) {}

  /** Saves which nodes the user expands or collapses in `view`, and restores them on reload. */
  rememberExpansion(view: vscode.TreeView<Node>, store: StateStore): vscode.Disposable {
    const memory = (this.memory = new ExpansionMemory(store));
    const save = (node: Node, expanded: boolean) => {
      const id = nodeId(node);
      if (id) memory.set(id, expanded);
    };
    return vscode.Disposable.from(
      view.onDidExpandElement((e) => save(e.element, true)),
      view.onDidCollapseElement((e) => save(e.element, false)),
    );
  }

  private state(node: Node, byDefault: boolean): vscode.TreeItemCollapsibleState {
    const id = nodeId(node);
    const open = id && this.memory ? this.memory.isExpanded(id, byDefault) : byDefault;
    return open ? vscode.TreeItemCollapsibleState.Expanded : vscode.TreeItemCollapsibleState.Collapsed;
  }

  refresh(): void {
    this.collections = undefined;
    this.items.clear();
    this.kids.clear();
    this.changed.fire(undefined);
  }

  /** Drop cached children for one item (e.g. after attaching a PDF). */
  invalidateChildren(itemKey: string): void {
    this.kids.delete(itemKey);
  }

  private getCollections(): Promise<ZoteroCollection[]> {
    if (!this.collections) {
      this.collections = this.client!.collections();
      this.collections.catch(() => (this.collections = undefined));
    }
    return this.collections;
  }

  private getItems(collectionKey?: string): Promise<ZoteroItem[]> {
    const cacheKey = `${collectionKey ?? '*'}|${this.search ?? ''}`;
    let p = this.items.get(cacheKey);
    if (!p) {
      p = this.client!.topItems({ collectionKey, sort: this.sort(), q: this.search });
      p.catch(() => this.items.delete(cacheKey));
      this.items.set(cacheKey, p);
    }
    return p;
  }

  children(itemKey: string): Promise<ZoteroItem[]> {
    let p = this.kids.get(itemKey);
    if (!p) {
      p = this.client!.children(itemKey);
      p.catch(() => this.kids.delete(itemKey));
      this.kids.set(itemKey, p);
    }
    return p;
  }

  async getChildren(node?: Node): Promise<Node[]> {
    if (!this.client) return [];
    try {
      if (!node) {
        if (this.search) return this.itemNodes(await this.getItems(), undefined, `No items match "${this.search}".`);
        const cols = await this.getCollections();
        return [new AllItemsNode(), ...cols.filter((c) => !c.data.parentCollection).map((c) => new CollectionNode(c))];
      }
      switch (node.kind) {
        case 'all':
          return this.itemNodes(await this.getItems(), undefined, 'Your library is empty.');
        case 'collection': {
          const key = node.collection.key;
          const [cols, items] = await Promise.all([this.getCollections(), this.getItems(key)]);
          const subs = cols.filter((c) => c.data.parentCollection === key).map((c) => new CollectionNode(c));
          return [...subs, ...this.itemNodes(items, key, subs.length ? undefined : 'This collection is empty.')];
        }
        case 'item': {
          const kids = (await this.children(node.item.key)).filter((k) => k.data.itemType === 'attachment');
          if (!kids.length) return [new MessageNode('No attachments')];
          return kids.map((k) => new AttachmentNode(k, node.item));
        }
        default:
          return [];
      }
    } catch (e) {
      return [new MessageNode(e instanceof Error ? e.message : String(e), 'error')];
    }
  }

  private itemNodes(items: ZoteroItem[], collectionKey: string | undefined, empty?: string): Node[] {
    const nodes: Node[] = items.map((i) =>
      i.data.itemType === 'attachment' ? new AttachmentNode(i) : new ItemNode(i, collectionKey),
    );
    return nodes.length || !empty ? nodes : [new MessageNode(empty)];
  }

  getTreeItem(node: Node): vscode.TreeItem {
    const C = vscode.TreeItemCollapsibleState;
    switch (node.kind) {
      case 'all': {
        const t = new vscode.TreeItem('All Items', this.state(node, true));
        t.id = nodeId(node);
        t.iconPath = new vscode.ThemeIcon('library');
        t.contextValue = 'all';
        return t;
      }
      case 'collection': {
        const c = node.collection;
        const t = new vscode.TreeItem(c.data.name, this.state(node, false));
        t.id = nodeId(node);
        t.iconPath = new vscode.ThemeIcon('folder');
        t.description = c.meta.numItems ? String(c.meta.numItems) : undefined;
        t.contextValue = 'collection';
        return t;
      }
      case 'item': {
        const { item } = node;
        const d = item.data;
        const t = new vscode.TreeItem(d.title || '(untitled)', item.meta.numChildren ? this.state(node, false) : C.None);
        t.id = nodeId(node);
        const year = item.meta.parsedDate?.slice(0, 4);
        const authors = authorsShort(item);
        t.description = authors && year ? `${authors} (${year})` : authors || year;
        t.iconPath = new vscode.ThemeIcon(TYPE_ICONS[d.itemType] ?? 'file-text');
        t.tooltip = itemTooltip(item);
        t.contextValue = node.collectionKey ? 'item.inCollection' : 'item';
        t.command = { command: 'rt4vsc.zotero.open', title: 'Open PDF', arguments: [node] };
        return t;
      }
      case 'attachment': {
        const d = node.item.data;
        const t = new vscode.TreeItem(d.title || d.filename || 'Attachment', C.None);
        t.description = node.parent ? undefined : d.filename;
        t.iconPath = new vscode.ThemeIcon(isPdf(node.item) ? 'file-pdf' : d.linkMode === 'linked_url' ? 'link' : 'file');
        t.contextValue = 'attachment';
        t.command = { command: 'rt4vsc.zotero.open', title: 'Open', arguments: [node] };
        return t;
      }
      case 'message': {
        const t = new vscode.TreeItem(node.text, C.None);
        t.iconPath = new vscode.ThemeIcon(node.icon);
        t.tooltip = node.text;
        return t;
      }
    }
  }
}

function itemTooltip(item: ZoteroItem): vscode.MarkdownString {
  const d = item.data;
  const md = new vscode.MarkdownString(undefined, true);
  md.appendMarkdown(`**${escape(d.title || '(untitled)')}**\n\n`);
  const authors = (d.creators ?? [])
    .map((c) => (c.lastName ? `${c.firstName ?? ''} ${c.lastName}`.trim() : c.name ?? ''))
    .filter(Boolean);
  if (authors.length) md.appendMarkdown(`${escape(authors.slice(0, 8).join(', '))}${authors.length > 8 ? ', …' : ''}\n\n`);
  const venue = (d.publicationTitle ?? d.proceedingsTitle ?? d.bookTitle ?? d.repository) as string | undefined;
  const line = [venue, d.date].filter(Boolean).join(', ');
  if (line) md.appendMarkdown(`_${escape(line)}_\n\n`);
  if (d.DOI) md.appendMarkdown(`DOI: ${escape(d.DOI)}\n\n`);
  if (d.abstractNote) {
    const a = d.abstractNote.length > 600 ? `${d.abstractNote.slice(0, 600)}…` : d.abstractNote;
    md.appendMarkdown(`---\n\n${escape(a)}`);
  }
  return md;
}

function escape(s: string): string {
  return s.replace(/[\\`*_{}[\]()#+\-.!|<>]/g, '\\$&');
}
