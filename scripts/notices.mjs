// Writes dist/THIRD-PARTY-NOTICES.txt: the licence of everything the .vsix contains that isn't ours.
// Run after both builds: the npm list comes from what esbuild really bundled (dist/npm-packages.json),
// the .NET list from the published server's deps.json.
import { existsSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import path from 'node:path';

const entries = [];
const add = (name, version, license, url, text) => {
  if (!license) throw new Error(`No licence found for ${name}@${version}`);
  entries.push({ name, version, license, url, text });
};
const licenseFile = (dir) => {
  const f = readdirSync(dir).filter((n) => /^(licen[cs]e|copying|notice)/i.test(n)).sort()[0];
  return f && readFileSync(path.join(dir, f), 'utf8').trim();
};

// ---- npm ----------------------------------------------------------------------------------------
const lock = JSON.parse(readFileSync('package-lock.json', 'utf8')).packages;
const shipped = new Set(JSON.parse(readFileSync('dist/npm-packages.json', 'utf8')));
/** mermaid.min.js is prebuilt, with its dependencies inside, so those are followed in the lockfile. */
const follow = (dir) => {
  shipped.add(dir);
  for (const dep of Object.keys(lock[dir]?.dependencies ?? {})) {
    let base = dir;
    let found;
    while (!(found = lock[`${base}/node_modules/${dep}`] && `${base}/node_modules/${dep}`) && base.includes('/node_modules/')) base = base.slice(0, base.lastIndexOf('/node_modules/'));
    found ||= lock[`node_modules/${dep}`] && `node_modules/${dep}`;
    if (found && !shipped.has(found)) follow(found);
  }
};
follow('node_modules/mermaid');
for (const dir of shipped) {
  const pkg = JSON.parse(readFileSync(path.join(dir, 'package.json'), 'utf8'));
  const text = licenseFile(dir);
  const repo = typeof pkg.repository === 'string' ? pkg.repository : pkg.repository?.url;
  // khroma states its licence only in its license file.
  add(pkg.name, pkg.version, pkg.license ?? (/MIT License/i.test(text ?? '') ? 'MIT' : undefined), repo ?? pkg.homepage, text);
}

// ---- NuGet --------------------------------------------------------------------------------------
const deps = JSON.parse(readFileSync('dist/xaml-server/UnoLsp.Server.deps.json', 'utf8'));
const nuget = process.env.NUGET_PACKAGES ?? path.join(homedir(), '.nuget/packages');
for (const [id, lib] of Object.entries(deps.libraries)) {
  if (lib.type !== 'package') continue;
  const [name, version] = id.split('/');
  const dir = path.join(nuget, name.toLowerCase(), version);
  if (!existsSync(dir)) throw new Error(`${dir} is missing; run npm run build:server first`);
  const spec = readFileSync(path.join(dir, readdirSync(dir).find((f) => f.endsWith('.nuspec'))), 'utf8');
  const tag = (t) => new RegExp(`<${t}(?: [^>]*)?>([^<]*)</${t}>`).exec(spec)?.[1].trim();
  const expression = /<license type="expression">([^<]*)</.exec(spec)?.[1];
  const text = [tag('copyright')?.replace('&#169;', '©'), licenseFile(dir)].filter(Boolean).join('\n\n');
  add(name, version, expression ?? 'see below', /<repository [^>]*url="([^"]*)"/.exec(spec)?.[1] ?? tag('projectUrl'), text);
}

// ---- Copied by hand -----------------------------------------------------------------------------
add('Lucide icons', '', 'ISC', 'https://github.com/lucide-icons/lucide', readFileSync('scripts/licenses/lucide.txt', 'utf8').trim());

entries.sort((a, b) => a.name.localeCompare(b.name));
const rule = '='.repeat(80);
writeFileSync(
  'dist/THIRD-PARTY-NOTICES.txt',
  `RT4VSC includes the third-party software below, each under its own licence.

Dictionaries, fonts, character maps and image decoders also have their licences beside them, in
dist/obsidian/dict, dist/obsidian/katex and dist/pdf. Source code for every component, including
elkjs (Eclipse Public License 2.0), is at the address given with it.

` +
    entries
      .map((e) => `${rule}\n${e.name}${e.version ? ` ${e.version}` : ''}\nLicence: ${e.license}\n${e.url ? `Source: ${e.url.replace(/^git\+/, '')}\n` : ''}\n${e.text || '(The package has no licence file; the standard text of the licence named above applies.)'}\n`)
      .join('\n'),
);
console.log(`dist/THIRD-PARTY-NOTICES.txt: ${entries.length} components`);
