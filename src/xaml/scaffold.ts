import * as fs from 'fs';
import * as path from 'path';
// Type-only: erased at compile time, so loading this module's pure functions
// (see test/unit/scaffold.test.mjs, run via plain `node --test`) never tries
// to resolve a real 'vscode' package. The vscode-facing functions below pull
// in the runtime module lazily via getVscode() instead.
import type * as vscode from 'vscode';

// ---------------------------------------------------------------------------
// Pure core — no vscode runtime dependency below this line down to the
// "vscode shell" marker. Exercised directly by test/unit/scaffold.test.mjs
// (node --test, no extension host required).
// ---------------------------------------------------------------------------

export const NAME_PATTERN = /^[A-Za-z_][A-Za-z0-9_]*$/;

export function isValidName(name: string): boolean {
  return NAME_PATTERN.test(name);
}

/**
 * Cheap regex extraction of <RootNamespace>...</RootNamespace> from raw csproj
 * text. A full XML parser is overkill for pulling one element out of an
 * MSBuild project file, and csproj files in practice don't hide this value
 * behind CDATA, comments, or namespaced attributes — a linear scan is enough.
 */
export function extractRootNamespace(csprojText: string): string | undefined {
  const match = /<RootNamespace>\s*([^<]*?)\s*<\/RootNamespace>/.exec(csprojText);
  const value = match?.[1]?.trim();
  return value ? value : undefined;
}

function sanitizeNamespaceSegment(segment: string): string {
  return segment.replace(/[^A-Za-z0-9_]/g, '_');
}

/**
 * Derives the namespace for a new file living in `targetDir`, given the
 * nearest ancestor `.csproj` at `csprojPath` (and its raw text, if it could
 * be read). Base namespace comes from <RootNamespace> when present, else the
 * csproj's filename without extension. Path segments between the csproj's
 * directory and targetDir are appended, '/' -> '.', each segment sanitized
 * (invalid namespace chars -> '_', empty segments skipped).
 */
export function deriveNamespace(
  targetDir: string,
  csprojPath: string,
  csprojText: string | undefined
): string {
  const csprojDir = path.dirname(csprojPath);
  const base =
    (csprojText && extractRootNamespace(csprojText)) ||
    path.basename(csprojPath).replace(/\.csproj$/i, '');

  const relative = path.relative(csprojDir, targetDir);
  if (!relative || relative === '.') {
    return base;
  }

  const segments = relative
    .split(path.sep)
    .map(sanitizeNamespaceSegment)
    .filter(segment => segment.length > 0);

  return [base, ...segments].join('.');
}

/**
 * Which UI frameworks a workspace uses, from its project files and whether it holds any `.axaml`
 * file. Decides which scaffolding commands the explorer context menu shows. Avalonia: an `.axaml`
 * file, or a project referencing an Avalonia package. Uno: a project on the Uno SDK or
 * referencing Uno.WinUI / Uno.UI. A workspace showing neither is treated as Uno, so the original
 * menu stays put for anything this cannot classify.
 */
export function detectFrameworks(
  csprojTexts: readonly string[],
  hasAxamlFile: boolean
): { avalonia: boolean; uno: boolean } {
  let avalonia = hasAxamlFile;
  let uno = false;
  for (const text of csprojTexts) {
    if (/Include="Avalonia(\.[^"]*)?"/i.test(text)) {
      avalonia = true;
    }
    if (/Sdk="Uno\.Sdk|Include="Uno\.(WinUI|UI)(\.[^"]*)?"/i.test(text)) {
      uno = true;
    }
  }
  return { avalonia, uno: uno || !avalonia };
}

/** Substitutes ${Namespace} and ${Name} placeholders in template text. */
export function renderTemplate(text: string, namespace: string, name: string): string {
  return text.replace(/\$\{Namespace\}/g, namespace).replace(/\$\{Name\}/g, name);
}

/**
 * Walks up from `startDir` looking for the nearest ancestor directory that
 * contains a `.csproj` file, stopping (inclusive) at `stopAtDir`. Returns
 * the absolute path to the csproj, or undefined if none was found within
 * that range. Node fs only — no vscode dependency, so it's also exercised
 * directly by the unit tests against the server's miniproject fixture.
 */
export function findNearestCsproj(startDir: string, stopAtDir: string): string | undefined {
  const stop = path.resolve(stopAtDir);
  let dir = path.resolve(startDir);

  for (;;) {
    let entries: string[] = [];
    try {
      entries = fs.readdirSync(dir);
    } catch {
      entries = [];
    }
    const csproj = entries.find(entry => entry.toLowerCase().endsWith('.csproj'));
    if (csproj) {
      return path.join(dir, csproj);
    }
    if (dir === stop) {
      return undefined;
    }
    const parent = path.dirname(dir);
    if (parent === dir) {
      return undefined; // reached filesystem root without finding stop or a csproj
    }
    dir = parent;
  }
}

// ---------------------------------------------------------------------------
// vscode-facing shell — I/O, prompts, command wiring.
// ---------------------------------------------------------------------------

export type ScaffoldKind =
  | 'Page'
  | 'UserControl'
  | 'ResourceDictionary'
  | 'AvaloniaWindow'
  | 'AvaloniaUserControl'
  | 'AvaloniaResourceDictionary'
  | 'AvaloniaStyles';

interface ScaffoldFile {
  template: string;
  suffix: string;
}

/** What the name prompt calls each kind. */
const KIND_LABELS: Record<ScaffoldKind, string> = {
  Page: 'Page',
  UserControl: 'UserControl',
  ResourceDictionary: 'ResourceDictionary',
  AvaloniaWindow: 'Avalonia Window',
  AvaloniaUserControl: 'Avalonia UserControl',
  AvaloniaResourceDictionary: 'Avalonia ResourceDictionary',
  AvaloniaStyles: 'Avalonia Styles',
};

const KIND_FILES: Record<ScaffoldKind, ScaffoldFile[]> = {
  Page: [
    { template: 'Page.xaml.tpl', suffix: '.xaml' },
    { template: 'Page.xaml.cs.tpl', suffix: '.xaml.cs' },
  ],
  UserControl: [
    { template: 'UserControl.xaml.tpl', suffix: '.xaml' },
    { template: 'UserControl.xaml.cs.tpl', suffix: '.xaml.cs' },
  ],
  ResourceDictionary: [
    { template: 'ResourceDictionary.xaml.tpl', suffix: '.xaml' },
  ],
  AvaloniaWindow: [
    { template: 'AvaloniaWindow.axaml.tpl', suffix: '.axaml' },
    { template: 'AvaloniaWindow.axaml.cs.tpl', suffix: '.axaml.cs' },
  ],
  AvaloniaUserControl: [
    { template: 'AvaloniaUserControl.axaml.tpl', suffix: '.axaml' },
    { template: 'AvaloniaUserControl.axaml.cs.tpl', suffix: '.axaml.cs' },
  ],
  AvaloniaResourceDictionary: [
    { template: 'AvaloniaResourceDictionary.axaml.tpl', suffix: '.axaml' },
  ],
  AvaloniaStyles: [
    { template: 'AvaloniaStyles.axaml.tpl', suffix: '.axaml' },
  ],
};

/** Every template file the scaffolder can read - exported for the unit test that checks each
 * one exists under templates/. */
export const TEMPLATE_FILES: readonly string[] = Object.values(KIND_FILES).flatMap(files =>
  files.map(file => file.template)
);

/** Lazily loads the real 'vscode' module — only called from inside the
 * vscode-facing functions below, never at module load time, so this file
 * stays importable from a plain Node process (see test/unit/scaffold.test.mjs). */
function getVscode(): typeof vscode {
  // eslint-disable-next-line @typescript-eslint/no-var-requires
  return require('vscode');
}

async function fileExists(uri: vscode.Uri): Promise<boolean> {
  const vscodeApi = getVscode();
  try {
    await vscodeApi.workspace.fs.stat(uri);
    return true;
  } catch {
    return false;
  }
}

/**
 * Explorer context menu passes the right-clicked Uri (which may be a file —
 * use its containing directory); command palette invocation passes
 * undefined, which falls back to the first workspace folder.
 */
async function resolveTargetDir(targetDir: vscode.Uri | undefined): Promise<vscode.Uri | undefined> {
  const vscodeApi = getVscode();
  if (targetDir) {
    try {
      const stat = await vscodeApi.workspace.fs.stat(targetDir);
      if (stat.type === vscodeApi.FileType.File) {
        return vscodeApi.Uri.joinPath(targetDir, '..');
      }
    } catch {
      // Uri doesn't exist on disk (shouldn't normally happen for an explorer
      // selection) — fall through and treat it as a directory as given.
    }
    return targetDir;
  }
  return vscodeApi.workspace.workspaceFolders?.[0]?.uri;
}

function sanitizeFallbackNamespace(segment: string): string {
  return segment.replace(/[^A-Za-z0-9_]/g, '_');
}

export async function newFromTemplate(
  kind: ScaffoldKind,
  targetDir: vscode.Uri | undefined,
  context: vscode.ExtensionContext
): Promise<void> {
  const vscodeApi = getVscode();

  const resolvedDir = await resolveTargetDir(targetDir);
  if (!resolvedDir) {
    void vscodeApi.window.showErrorMessage(
      'RT4VSC XAML: open a folder or workspace before scaffolding.'
    );
    return;
  }

  const name = await vscodeApi.window.showInputBox({
    prompt: `Name for the new ${KIND_LABELS[kind]}`,
    placeHolder: 'MyControl',
    validateInput: (value: string) =>
      isValidName(value)
        ? undefined
        : 'Name must match ^[A-Za-z_][A-Za-z0-9_]*$ — letters, digits, underscore; cannot start with a digit.',
  });
  if (!name) {
    return; // cancelled
  }

  const workspaceFolder = vscodeApi.workspace.getWorkspaceFolder(resolvedDir);
  const stopAtDir = workspaceFolder?.uri.fsPath ?? resolvedDir.fsPath;
  const csprojPath = findNearestCsproj(resolvedDir.fsPath, stopAtDir);

  let namespace: string;
  if (csprojPath) {
    const csprojText = await fs.promises.readFile(csprojPath, 'utf8').catch(() => undefined);
    namespace = deriveNamespace(resolvedDir.fsPath, csprojPath, csprojText);
  } else {
    // No .csproj found between targetDir and the workspace root: fall back
    // to the target directory's own folder name so the generated file still
    // has a plausible, non-empty namespace instead of silently using "".
    const fallback = sanitizeFallbackNamespace(path.basename(resolvedDir.fsPath));
    namespace = fallback || 'App';
  }

  const files = KIND_FILES[kind].map(spec => ({
    spec,
    uri: vscodeApi.Uri.joinPath(resolvedDir, `${name}${spec.suffix}`),
  }));

  // Atomic check: verify none of the target files exist before writing any.
  for (const file of files) {
    if (await fileExists(file.uri)) {
      void vscodeApi.window.showErrorMessage(
        `RT4VSC XAML: ${file.uri.fsPath} already exists — nothing was created.`
      );
      return;
    }
  }

  for (const file of files) {
    const templatePath = context.asAbsolutePath(path.join('resources', 'xaml', 'templates', file.spec.template));
    const raw = await fs.promises.readFile(templatePath, 'utf8');
    const rendered = renderTemplate(raw, namespace, name);
    await vscodeApi.workspace.fs.writeFile(file.uri, Buffer.from(rendered, 'utf8'));
  }

  const xamlFile = files.find(file => file.spec.suffix === '.xaml' || file.spec.suffix === '.axaml');
  if (xamlFile) {
    const document = await vscodeApi.workspace.openTextDocument(xamlFile.uri);
    await vscodeApi.window.showTextDocument(document);
  }
}
