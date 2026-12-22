import * as vscode from 'vscode';
import { createHash } from 'node:crypto';
import * as path from 'node:path';
import { bibHtmlToText, ZoteroClient, ZoteroError, type ZoteroItem } from './api';
import { doiFor, lookup, parseIdentifier, type Identifier } from './importers';
import { AttachmentNode, CollectionNode, isPdf, ItemNode, LibraryTree, type Node } from './tree';
import { VIEW_TYPE as PDF_VIEW_TYPE } from '../pdf/viewer';
import { openLink } from '../browser';
import { isOn } from '../features';

const SECRET_KEY = 'rt4vsc.zotero.apiKey';
const STATE_USER = 'rt4vsc.zotero.user'; // { userID, username, apiKeyHash }

interface UserState {
  userID: number;
  username: string;
  keyHash: string;
}

const cfg = () => vscode.workspace.getConfiguration('rt4vsc.zotero');
const hash = (s: string) => createHash('sha256').update(s).digest('hex').slice(0, 16);

export async function activate(context: vscode.ExtensionContext): Promise<void> {
  const tree = new LibraryTree(() => cfg().get<string>('sort', 'dateAdded'));
  const view = vscode.window.createTreeView('rt4vsc.zotero.library', {
    treeDataProvider: tree,
    canSelectMany: true,
    showCollapseAll: true,
  });
  context.subscriptions.push(view, tree.rememberExpansion(view, context.globalState));

  let user: UserState | undefined;

  async function connect(): Promise<void> {
    const apiKey = await context.secrets.get(SECRET_KEY);
    tree.client = undefined;
    if (apiKey) {
      user = context.globalState.get<UserState>(STATE_USER);
      if (!user || user.keyHash !== hash(apiKey)) {
        try {
          const info = await ZoteroClient.keyInfo(apiKey);
          user = { userID: info.userID, username: info.username, keyHash: hash(apiKey) };
          await context.globalState.update(STATE_USER, user);
        } catch (e) {
          vscode.window.showErrorMessage(`Zotero: ${msg(e)}`);
          user = undefined;
        }
      }
      if (user) {
        const groupId = cfg().get<string>('groupId', '').trim();
        tree.client = new ZoteroClient(apiKey, groupId ? `groups/${groupId}` : `users/${user.userID}`);
      }
    }
    await vscode.commands.executeCommand('setContext', 'rt4vsc.zotero.configured', !!tree.client);
    tree.refresh();
  }

  const client = (): ZoteroClient => {
    if (!tree.client) throw new Error('Set your Zotero API key first (Zotero: Set API Key).');
    return tree.client;
  };

  /** Nodes a command should act on: the multi-selection if any, else the clicked node, else the view selection. */
  const targets = (node?: Node, nodes?: readonly Node[]): readonly Node[] =>
    nodes?.length ? nodes : node ? [node] : view.selection;

  const itemsOf = (node?: Node, nodes?: readonly Node[]): ZoteroItem[] =>
    targets(node, nodes).flatMap((n) => (n.kind === 'item' || n.kind === 'attachment' ? [n.item] : []));

  /** Collection new items should land in, based on where the user invoked the command. */
  const targetCollection = (node?: Node): string | undefined => {
    const n = node ?? view.selection[0];
    if (n instanceof CollectionNode) return n.collection.key;
    if (n instanceof ItemNode) return n.collectionKey;
    return undefined;
  };

  const register = (id: string, fn: (...args: any[]) => unknown) =>
    context.subscriptions.push(
      vscode.commands.registerCommand(id, async (...args: any[]) => {
        try {
          await fn(...args);
        } catch (e) {
          vscode.window.showErrorMessage(`Zotero: ${msg(e)}`);
        }
      }),
    );

  // ---- account ---------------------------------------------------------------

  register('rt4vsc.zotero.setApiKey', async () => {
    const apiKey = (
      await vscode.window.showInputBox({
        title: 'Zotero API key',
        prompt: 'Create one at zotero.org/settings/keys/new with library and write access.',
        password: true,
        ignoreFocusOut: true,
      })
    )?.trim();
    if (!apiKey) return;
    const info = await ZoteroClient.keyInfo(apiKey);
    if (!info.access.user?.library) {
      throw new Error('This key has no access to your personal library. Edit it on zotero.org and tick "Allow library access".');
    }
    await context.secrets.store(SECRET_KEY, apiKey);
    await context.globalState.update(STATE_USER, { userID: info.userID, username: info.username, keyHash: hash(apiKey) });
    await connect();
    const warn = info.access.user.write ? '' : ' This key is read-only, so adding and removing items will fail.';
    const files = info.access.user.files === false ? ' It also lacks file access, so PDFs can\'t be opened.' : '';
    vscode.window.showInformationMessage(`Zotero: connected as ${info.username}.${warn}${files}`);
  });

  register('rt4vsc.zotero.clearApiKey', async () => {
    await context.secrets.delete(SECRET_KEY);
    await context.globalState.update(STATE_USER, undefined);
    await connect();
  });

  // ---- browsing --------------------------------------------------------------

  register('rt4vsc.zotero.refresh', () => tree.refresh());

  register('rt4vsc.zotero.search', async () => {
    const q = await vscode.window.showInputBox({
      title: 'Search Zotero',
      prompt: 'Matches title, creator and year',
      value: tree.search,
    });
    if (q === undefined) return;
    tree.search = q.trim() || undefined;
    view.message = tree.search ? `Search: "${tree.search}"` : undefined;
    await vscode.commands.executeCommand('setContext', 'rt4vsc.zotero.searching', !!tree.search);
    tree.refresh();
  });

  register('rt4vsc.zotero.clearSearch', async () => {
    tree.search = undefined;
    view.message = undefined;
    await vscode.commands.executeCommand('setContext', 'rt4vsc.zotero.searching', false);
    tree.refresh();
  });

  // ---- reading ---------------------------------------------------------------

  async function openAttachment(att: ZoteroItem): Promise<void> {
    const d = att.data;
    if (d.linkMode === 'linked_url') {
      if (d.url) await openLink(d.url);
      return;
    }
    if (d.linkMode === 'linked_file') {
      throw new Error(
        `"${d.title}" is a linked file that lives on the computer it was added from, so it isn't on zotero.org.`,
      );
    }
    const filename = (d.filename || `${att.key}.pdf`).replace(/[\\/:*?"<>|]/g, '_');
    const dir = vscode.Uri.joinPath(context.globalStorageUri, 'files', att.key);
    const file = vscode.Uri.joinPath(dir, filename);

    let cached = false;
    try {
      const bytes = await vscode.workspace.fs.readFile(file);
      cached = !d.md5 || createHash('md5').update(bytes).digest('hex') === d.md5;
    } catch {
      /* not cached */
    }

    if (!cached) {
      const data = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: `Downloading ${filename}…` },
        async () => {
          try {
            return await client().downloadFile(att.key);
          } catch (e) {
            if (e instanceof ZoteroError && e.status === 404) {
              throw new Error(
                `"${filename}" isn't stored on zotero.org. Files only sync here if Zotero file syncing uses Zotero storage (not WebDAV) and the desktop app has finished uploading it.`,
              );
            }
            throw e;
          }
        },
      );
      await vscode.workspace.fs.createDirectory(dir);
      await vscode.workspace.fs.writeFile(file, data);
    }
    // PDFs open in RT4VSC's own viewer (src/pdf) unless it's off; anything else with whatever editor handles it.
    if (isOn('pdf') && (filename.toLowerCase().endsWith('.pdf') || d.contentType === 'application/pdf')) {
      await vscode.commands.executeCommand('vscode.openWith', file, PDF_VIEW_TYPE, { preview: false });
    } else {
      await vscode.commands.executeCommand('vscode.open', file, { preview: false });
    }
  }

  register('rt4vsc.zotero.open', async (node?: Node) => {
    const n = node ?? view.selection[0];
    if (!n) return;
    if (n.kind === 'attachment') return openAttachment(n.item);
    if (n.kind !== 'item') return;

    const atts = (await tree.children(n.item.key)).filter((k) => k.data.itemType === 'attachment');
    const pdfs = atts.filter(isPdf);
    const candidates = pdfs.length ? pdfs : atts;
    if (candidates.length === 1) return openAttachment(candidates[0]);
    if (candidates.length > 1) {
      const pick = await vscode.window.showQuickPick(
        candidates.map((a) => ({ label: a.data.title || a.data.filename || a.key, description: a.data.filename, a })),
        { title: 'Open which attachment?' },
      );
      if (pick) await openAttachment(pick.a);
      return;
    }
    const actions = ['Attach PDF…', ...(n.item.data.url ? ['Open URL'] : [])];
    const choice = await vscode.window.showInformationMessage(`"${n.item.data.title}" has no PDF.`, ...actions);
    if (choice === 'Open URL') await openLink(n.item.data.url!);
    if (choice === 'Attach PDF…') await vscode.commands.executeCommand('rt4vsc.zotero.attachPdf', n);
  });

  register('rt4vsc.zotero.openInWeb', (node?: Node, nodes?: Node[]) => {
    const groupId = cfg().get<string>('groupId', '').trim();
    for (const item of itemsOf(node, nodes)) {
      const base = groupId ? `groups/${groupId}` : user?.username;
      void openLink(`https://www.zotero.org/${base}/items/${item.key}`);
    }
  });

  // ---- citing ----------------------------------------------------------------

  register('rt4vsc.zotero.copyBibtex', async (node?: Node, nodes?: Node[]) => {
    const items = itemsOf(node, nodes).filter((i) => i.data.itemType !== 'attachment');
    if (!items.length) return;
    const entries = await Promise.all(items.map((i) => client().formatted(i.key, 'bibtex')));
    await vscode.env.clipboard.writeText(entries.join('\n\n') + '\n');
    vscode.window.setStatusBarMessage(`Copied BibTeX for ${items.length} item(s)`, 3000);
  });

  register('rt4vsc.zotero.copyCitation', async (node?: Node, nodes?: Node[]) => {
    const items = itemsOf(node, nodes).filter((i) => i.data.itemType !== 'attachment');
    if (!items.length) return;
    const style = cfg().get<string>('citationStyle', 'apa');
    const entries = await Promise.all(items.map((i) => client().formatted(i.key, 'bib', style)));
    await vscode.env.clipboard.writeText(entries.map(bibHtmlToText).join('\n'));
    vscode.window.setStatusBarMessage(`Copied ${style} citation for ${items.length} item(s)`, 3000);
  });

  // ---- adding ----------------------------------------------------------------

  /** Look up an identifier and create the item. Returns the new key, or undefined if the user backed out. */
  async function createFromIdentifier(id: Identifier, collectionKey?: string): Promise<string | undefined> {
    const doi = doiFor(id);
    const dupes = await client().findAnywhere(doi).catch(() => []);
    const dupe = dupes.find((d) => d.data.itemType !== 'attachment');
    if (dupe) {
      const go = await vscode.window.showWarningMessage(
        `"${dupe.data.title}" already looks like it's in your library.`,
        'Add Anyway',
      );
      if (go !== 'Add Anyway') return undefined;
    }
    const item = await lookup(id);
    if (collectionKey) item.collections = [collectionKey];
    const [key] = await client().createItems([item]);
    return key;
  }

  register('rt4vsc.zotero.addByIdentifier', async (node?: Node) => {
    const raw = await vscode.window.showInputBox({
      title: 'Add to Zotero',
      prompt: 'DOI, arXiv ID, or a doi.org / arxiv.org link',
      placeHolder: '10.1038/nature14539  or  2401.12345',
      ignoreFocusOut: true,
    });
    if (!raw) return;
    const id = parseIdentifier(raw);
    if (!id) throw new Error(`"${raw}" doesn't look like a DOI or arXiv ID.`);
    const collectionKey = targetCollection(node);

    const result = await vscode.window.withProgress(
      { location: vscode.ProgressLocation.Notification, title: `Adding ${id.kind === 'doi' ? id.doi : `arXiv:${id.id}`}…` },
      async (progress) => {
        const key = await createFromIdentifier(id, collectionKey);
        if (!key) return undefined;
        let attached = false;
        if (id.kind === 'arxiv' && cfg().get<boolean>('attachArxivPdf', true)) {
          progress.report({ message: 'attaching PDF from arXiv' });
          try {
            const res = await fetch(`https://arxiv.org/pdf/${id.id}`);
            if (!res.ok) throw new Error(String(res.status));
            const data = Buffer.from(await res.arrayBuffer());
            await client().uploadAttachment({
              parentItem: key,
              filename: `${id.id.replace('/', '_')}.pdf`,
              title: 'arXiv PDF',
              data,
            });
            attached = true;
          } catch (e) {
            vscode.window.showWarningMessage(`Zotero: added the paper, but attaching the arXiv PDF failed: ${msg(e)}`);
          }
        }
        return { key, attached };
      },
    );
    if (!result) return;
    tree.refresh();

    if (!result.attached) {
      const choice = await vscode.window.showInformationMessage('Added to Zotero.', 'Attach PDF…');
      if (choice) await attachFiles(result.key);
    } else {
      const choice = await vscode.window.showInformationMessage('Added to Zotero with PDF.', 'Open PDF');
      if (choice) {
        const atts = (await client().children(result.key)).filter(isPdf);
        if (atts[0]) await openAttachment(atts[0]);
      }
    }
  });

  async function pickPdfs(many: boolean): Promise<vscode.Uri[] | undefined> {
    return vscode.window.showOpenDialog({
      canSelectMany: many,
      filters: { PDF: ['pdf'], 'All files': ['*'] },
      openLabel: 'Add to Zotero',
    });
  }

  async function uploadFile(uri: vscode.Uri, opts: { parentItem?: string; collections?: string[] }): Promise<void> {
    const data = Buffer.from(await vscode.workspace.fs.readFile(uri));
    const filename = path.basename(uri.fsPath);
    await client().uploadAttachment({
      ...opts,
      filename,
      title: opts.parentItem ? 'Full Text PDF' : filename.replace(/\.pdf$/i, ''),
      contentType: /\.pdf$/i.test(filename) ? 'application/pdf' : 'application/octet-stream',
      data,
    });
  }

  async function attachFiles(parentKey: string): Promise<void> {
    const uris = await pickPdfs(true);
    if (!uris?.length) return;
    await vscode.window.withProgress(
      { location: vscode.ProgressLocation.Notification, title: 'Uploading to Zotero…' },
      async () => {
        for (const uri of uris) await uploadFile(uri, { parentItem: parentKey });
      },
    );
    tree.invalidateChildren(parentKey);
    tree.refresh();
  }

  register('rt4vsc.zotero.attachPdf', async (node?: Node) => {
    const n = node ?? view.selection[0];
    if (!(n instanceof ItemNode)) throw new Error('Select a paper to attach the PDF to.');
    await attachFiles(n.item.key);
  });

  register('rt4vsc.zotero.addPdf', async (node?: Node) => {
    const uris = await pickPdfs(true);
    if (!uris?.length) return;
    const collectionKey = targetCollection(node);
    const raw =
      uris.length === 1
        ? await vscode.window.showInputBox({
            title: `Add ${path.basename(uris[0].fsPath)}`,
            prompt: 'Optional: the paper\'s DOI or arXiv ID, so it gets full metadata. Leave empty to add the PDF on its own.',
            ignoreFocusOut: true,
          })
        : '';
    if (raw === undefined) return;
    const id = raw.trim() ? parseIdentifier(raw) : undefined;
    if (raw.trim() && !id) throw new Error(`"${raw}" doesn't look like a DOI or arXiv ID.`);

    await vscode.window.withProgress(
      { location: vscode.ProgressLocation.Notification, title: 'Adding to Zotero…' },
      async () => {
        if (id) {
          const key = await createFromIdentifier(id, collectionKey);
          if (key) await uploadFile(uris[0], { parentItem: key });
        } else {
          for (const uri of uris) await uploadFile(uri, { collections: collectionKey ? [collectionKey] : [] });
        }
      },
    );
    tree.refresh();
  });

  // ---- removing --------------------------------------------------------------

  register('rt4vsc.zotero.removeFromCollection', async (node?: Node, nodes?: Node[]) => {
    const picks = targets(node, nodes).filter((n): n is ItemNode => n instanceof ItemNode && !!n.collectionKey);
    for (const n of picks) await client().removeFromCollection(n.item, n.collectionKey!);
    if (picks.length) tree.refresh();
  });

  register('rt4vsc.zotero.trash', async (node?: Node, nodes?: Node[]) => {
    const items = itemsOf(node, nodes);
    if (!items.length) return;
    const what = items.length === 1 ? `"${items[0].data.title || items[0].data.filename}"` : `${items.length} items`;
    const ok = await vscode.window.showWarningMessage(
      `Move ${what} to the Zotero trash?`,
      { modal: true, detail: 'You can restore it from the trash on zotero.org or in the Zotero app.' },
      'Move to Trash',
    );
    if (ok !== 'Move to Trash') return;
    for (const item of items) await client().trash(item);
    for (const n of targets(node, nodes)) if (n instanceof AttachmentNode && n.parent) tree.invalidateChildren(n.parent.key);
    tree.refresh();
  });

  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration((e) => {
      if (e.affectsConfiguration('rt4vsc.zotero.groupId')) connect();
      else if (e.affectsConfiguration('rt4vsc.zotero.sort')) tree.refresh();
    }),
    context.secrets.onDidChange((e) => {
      if (e.key === SECRET_KEY) connect();
    }),
  );

  await connect();
}

function msg(e: unknown): string {
  return e instanceof Error ? e.message : String(e);
}

