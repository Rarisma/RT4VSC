import { test } from 'node:test';
import assert from 'node:assert/strict';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { fileURLToPath } from 'node:url';

// Imports the tsc-compiled CommonJS output (see package.json's "test:unit"
// script: `tsc -p tsconfig.json && node --test test/unit/`). scaffold.ts's
// vscode dependency is `import type`-only plus a lazily-called require()
// inside the vscode-facing functions, so loading this module here never
// touches the (nonexistent, outside the extension host) 'vscode' package —
// only the pure namespace/template functions below are exercised.
import {
  isValidName,
  extractRootNamespace,
  deriveNamespace,
  renderTemplate,
  findNearestCsproj,
  detectFrameworks,
  TEMPLATE_FILES,
} from '../../../out/xaml/scaffold.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '../../..');
const miniprojectDir = path.join(repoRoot, 'xaml-server/UnoLsp.Tests/fixtures/miniproject');
const miniCsproj = path.join(miniprojectDir, 'Mini.csproj');

test('isValidName accepts identifiers matching ^[A-Za-z_][A-Za-z0-9_]*$', () => {
  assert.equal(isValidName('SettingsPage'), true);
  assert.equal(isValidName('_Foo'), true);
  assert.equal(isValidName('abc123'), true);
  assert.equal(isValidName('A'), true);
});

test('isValidName rejects invalid identifiers', () => {
  assert.equal(isValidName('123abc'), false, 'cannot start with a digit');
  assert.equal(isValidName('My-Page'), false, 'no hyphens');
  assert.equal(isValidName('My Page'), false, 'no spaces');
  assert.equal(isValidName(''), false, 'not empty');
  assert.equal(isValidName('My.Page'), false, 'no dots');
});

test('extractRootNamespace finds <RootNamespace> when present', () => {
  const csproj = `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <RootNamespace>Mini.App</RootNamespace>
  </PropertyGroup>
</Project>`;
  assert.equal(extractRootNamespace(csproj), 'Mini.App');
});

test('extractRootNamespace returns undefined when absent', () => {
  const csproj = `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
  </PropertyGroup>
</Project>`;
  assert.equal(extractRootNamespace(csproj), undefined);
});

test('extractRootNamespace treats a blank element as absent', () => {
  const csproj = '<Project><PropertyGroup><RootNamespace></RootNamespace></PropertyGroup></Project>';
  assert.equal(extractRootNamespace(csproj), undefined);
});

test('deriveNamespace: RootNamespace present, target dir == csproj dir -> base only', () => {
  const csprojPath = '/repo/Mini.csproj';
  const csprojText = '<Project><PropertyGroup><RootNamespace>Mini.App</RootNamespace></PropertyGroup></Project>';
  assert.equal(deriveNamespace('/repo', csprojPath, csprojText), 'Mini.App');
});

test('deriveNamespace: nested folder appends dotted, sanitized segments', () => {
  const csprojPath = '/repo/Mini.csproj';
  const csprojText = '<Project><PropertyGroup><RootNamespace>Mini.App</RootNamespace></PropertyGroup></Project>';
  assert.equal(
    deriveNamespace('/repo/Views/Settings', csprojPath, csprojText),
    'Mini.App.Views.Settings'
  );
});

test('deriveNamespace: sanitizes invalid namespace characters in path segments to _', () => {
  const csprojPath = '/repo/Mini.csproj';
  const csprojText = '<Project><PropertyGroup><RootNamespace>Mini.App</RootNamespace></PropertyGroup></Project>';
  assert.equal(
    deriveNamespace('/repo/My-Views/Sub Folder', csprojPath, csprojText),
    'Mini.App.My_Views.Sub_Folder'
  );
});

test('deriveNamespace: falls back to csproj filename (sans extension) when RootNamespace absent', () => {
  const csprojPath = '/repo/Contoso.Widgets.csproj';
  assert.equal(deriveNamespace('/repo', csprojPath, undefined), 'Contoso.Widgets');
  assert.equal(
    deriveNamespace('/repo/Views', csprojPath, undefined),
    'Contoso.Widgets.Views'
  );
});

test('deriveNamespace: falls back to csproj filename when csproj text has no RootNamespace element', () => {
  const csprojPath = '/repo/Contoso.Widgets.csproj';
  const csprojText = '<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>';
  assert.equal(deriveNamespace('/repo', csprojPath, csprojText), 'Contoso.Widgets');
});

test('renderTemplate substitutes both ${Namespace} and ${Name}, all occurrences', () => {
  const template =
    '<Page x:Class="${Namespace}.${Name}" xmlns:local="using:${Namespace}"></Page>';
  const rendered = renderTemplate(template, 'Mini.App.Views', 'SettingsPage');
  assert.equal(
    rendered,
    '<Page x:Class="Mini.App.Views.SettingsPage" xmlns:local="using:Mini.App.Views"></Page>'
  );
});

test('renderTemplate leaves text with no placeholders untouched', () => {
  const template = '<ResourceDictionary></ResourceDictionary>';
  assert.equal(renderTemplate(template, 'Mini.App', 'Colors'), template);
});

test('findNearestCsproj locates Mini.csproj from an existing subdirectory (Controls/)', () => {
  const found = findNearestCsproj(path.join(miniprojectDir, 'Controls'), miniprojectDir);
  assert.equal(found, miniCsproj);
});

test('findNearestCsproj locates Mini.csproj by walking up from a not-yet-created nested target dir', () => {
  // Right-clicking "New Page" targets a folder that doesn't have to exist yet
  // relative to the csproj — findNearestCsproj degrades readdirSync failures
  // to "no csproj here" and keeps walking up.
  const notYetCreated = path.join(miniprojectDir, 'Views', 'Settings');
  const found = findNearestCsproj(notYetCreated, miniprojectDir);
  assert.equal(found, miniCsproj);
});

test('findNearestCsproj stops at stopAtDir and returns undefined if nothing found', () => {
  // stopAtDir itself has no csproj (Controls/ has none), and we refuse to
  // walk past it even though a real csproj exists one level further up.
  const found = findNearestCsproj(
    path.join(miniprojectDir, 'Controls'),
    path.join(miniprojectDir, 'Controls')
  );
  assert.equal(found, undefined);
});

// --- End-to-end example matching the task report: SettingsPage scaffolded
// into server/UnoLsp.Tests/fixtures/miniproject/Views/Settings/ -------------

test('rendered example: SettingsPage in miniproject/Views/Settings', () => {
  const targetDir = path.join(miniprojectDir, 'Views', 'Settings');
  const csprojPath = findNearestCsproj(targetDir, miniprojectDir);
  assert.equal(csprojPath, miniCsproj);

  const csprojText = fs.readFileSync(csprojPath, 'utf8');
  const namespace = deriveNamespace(targetDir, csprojPath, csprojText);
  assert.equal(namespace, 'Mini.App.Views.Settings');

  const pageXamlTpl = fs.readFileSync(
    path.join(repoRoot, 'resources/xaml/templates/Page.xaml.tpl'),
    'utf8'
  );
  const pageCsTpl = fs.readFileSync(
    path.join(repoRoot, 'resources/xaml/templates/Page.xaml.cs.tpl'),
    'utf8'
  );

  const renderedXaml = renderTemplate(pageXamlTpl, namespace, 'SettingsPage');
  const renderedCs = renderTemplate(pageCsTpl, namespace, 'SettingsPage');

  assert.match(renderedXaml, /x:Class="Mini\.App\.Views\.Settings\.SettingsPage"/);
  assert.match(renderedXaml, /xmlns:local="using:Mini\.App\.Views\.Settings"/);
  assert.match(renderedCs, /namespace Mini\.App\.Views\.Settings;/);
  assert.match(renderedCs, /public sealed partial class SettingsPage : Page/);

  // Printed for the task report (`npm run test:unit` shows it in the test
  // output too, via node:test's stdout passthrough).
  console.log('\n--- rendered example: SettingsPage in miniproject/Views/Settings ---');
  console.log('namespace:', namespace);
  console.log('files: SettingsPage.xaml, SettingsPage.xaml.cs');
  console.log('\nSettingsPage.xaml:\n' + renderedXaml);
  console.log('\nSettingsPage.xaml.cs:\n' + renderedCs);
});

test('detectFrameworks recognises Avalonia from a package reference or an .axaml file', () => {
  const avaloniaCsproj = '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Avalonia" /></ItemGroup></Project>';
  assert.deepEqual(detectFrameworks([avaloniaCsproj], false), { avalonia: true, uno: false });
  assert.deepEqual(detectFrameworks([], true), { avalonia: true, uno: false });
  assert.deepEqual(
    detectFrameworks(['<PackageReference Include="Avalonia.Themes.Fluent" Version="12.1.5" />'], false),
    { avalonia: true, uno: false }
  );
});

test('detectFrameworks recognises Uno, and defaults to Uno when nothing matches', () => {
  assert.deepEqual(detectFrameworks(['<Project Sdk="Uno.Sdk"></Project>'], false), { avalonia: false, uno: true });
  assert.deepEqual(detectFrameworks(['<PackageReference Include="Uno.WinUI" />'], false), { avalonia: false, uno: true });
  assert.deepEqual(detectFrameworks(['<Project Sdk="Microsoft.NET.Sdk" />'], false), { avalonia: false, uno: true });
  assert.deepEqual(
    detectFrameworks(['<Project Sdk="Uno.Sdk" />', '<PackageReference Include="Avalonia" />'], false),
    { avalonia: true, uno: true }
  );
});

test('every scaffold template exists under templates/', () => {
  for (const template of TEMPLATE_FILES) {
    assert.ok(fs.existsSync(path.join(repoRoot, 'resources', 'xaml', 'templates', template)), template);
  }
});

test('Avalonia templates render namespace and name', () => {
  const raw = fs.readFileSync(path.join(repoRoot, 'resources', 'xaml', 'templates', 'AvaloniaWindow.axaml.tpl'), 'utf8');
  const rendered = renderTemplate(raw, 'Mini.App.Views', 'MainWindow');
  assert.match(rendered, /x:Class="Mini\.App\.Views\.MainWindow"/);
  assert.match(rendered, /xmlns="https:\/\/github\.com\/avaloniaui"/);
});
