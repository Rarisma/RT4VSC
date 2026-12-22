// Checks on package.json that nothing else would catch until a user hit them.
import * as assert from 'node:assert/strict';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { test } from 'node:test';

const root = path.resolve(__dirname, '../..');
const pkg = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8'));
const settings: Record<string, { scope?: string; description?: string; markdownDescription?: string }> = Object.assign(
  {},
  ...pkg.contributes.configuration.map((c: { properties: object }) => c.properties),
);
const sources = (dir: string): string =>
  (fs.readdirSync(path.join(root, dir), { recursive: true }) as string[])
    .filter((f) => f.endsWith('.ts') && !f.includes('test'))
    .map((f) => fs.readFileSync(path.join(root, dir, f), 'utf8'))
    .join('\n');

test("a folder's settings can't choose which programs run", () => {
  const restricted: string[] = pkg.capabilities.untrustedWorkspaces.restrictedConfigurations;
  // Which executable to run: user or remote settings only, whether or not the workspace is trusted.
  const executables = ['rt4vsc.tmux.path', 'rt4vsc.pi.command', 'rt4vsc.markdown.export.pandocPath'];
  // How it's run: the workspace may set these once it's trusted.
  const options = ['rt4vsc.pi.args', 'rt4vsc.pi.env', 'rt4vsc.pi.cwd', 'rt4vsc.markdown.export.pdfEngine', 'rt4vsc.markdown.export.pandocArgs'];
  for (const s of executables) assert.equal(settings[s]?.scope, 'machine', s);
  for (const s of options) assert.equal(settings[s]?.scope, 'machine-overridable', s);
  for (const s of [...executables, ...options]) assert.ok(restricted.includes(s), `${s} is in restrictedConfigurations`);
  // A new setting named like one of these has to be added above.
  const suspicious = Object.keys(settings).filter((s) => /(path|command|args|env|cwd|engine|executable)$/i.test(s));
  assert.deepEqual(suspicious.sort(), [...executables, ...options].sort());
});

test('every setting has a description, and every command is implemented', () => {
  for (const [id, s] of Object.entries(settings)) assert.ok(s.description || s.markdownDescription, id);
  const src = sources('src');
  for (const { command } of pkg.contributes.commands as { command: string }[]) {
    // Some ids are built from a prefix and a list (rt4vsc.pdf.${name}).
    const last = command.slice(command.lastIndexOf('.') + 1);
    assert.ok(src.includes(`'${command}'`) || src.includes(`'${last}'`) || new RegExp(`\\b${last}\\b`).test(src), command);
  }
});

test('files the manifest points at exist', () => {
  const files: string[] = [pkg.icon, ...pkg.contributes.languages.map((l: { configuration: string }) => l.configuration), ...pkg.contributes.grammars.map((g: { path: string }) => g.path)];
  for (const f of files) assert.ok(fs.existsSync(path.join(root, f)), f);
});

test('turning a feature off hides everything it adds', () => {
  const c = pkg.contributes;
  const features = Object.keys(settings).flatMap((s) => /^rt4vsc\.(\w+)\.enabled$/.exec(s)?.[1] ?? []);
  assert.equal(features.length, 7);
  const featureOf = (id = '') => features.find((f) => id.startsWith(`rt4vsc.${f}.`));
  const check = (where: string, id: string, when = '') => {
    const f = featureOf(id);
    if (!f || when === 'false' || when.includes('view == rt4vsc.')) return; // never shown, or shown only in a hidden view
    assert.match(when, new RegExp(`^config\\.rt4vsc\\.${f}\\.enabled($| && (?!.*\\|\\|)| && \\(.*\\)$)`), `${where}: ${id}`);
  };
  for (const v of Object.values<any[]>(c.views).flat()) check('views', v.id, v.when);
  for (const k of c.keybindings) check('keybindings', k.command, k.when);
  for (const [menu, items] of Object.entries<any[]>(c.menus)) {
    if (!menu.startsWith('rt4vsc.')) for (const m of items) check(menu, m.command ?? m.submenu, m.when); // our submenus are hidden whole
  }
  // Commands are in the palette unless an entry says otherwise.
  const palette = new Map<string, string>(c.menus.commandPalette.map((m: any) => [m.command, m.when]));
  for (const { command } of c.commands) if (featureOf(command)) assert.ok(palette.has(command), `commandPalette: ${command}`);
});
