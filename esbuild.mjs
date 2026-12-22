import { build } from 'esbuild';
import { cpSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { privateAddon, withPrivate } from './scripts/private.mjs';

if (withPrivate) console.log('Including the private add-on (private/). Use --public to leave it out.');
/** Folders of the npm packages that end up in the build, for scripts/notices.mjs. */
const packages = new Set(['mermaid', 'katex', 'pdfjs-dist', '@vscode/codicons', 'dictionary-en', 'dictionary-en-gb'].map((p) => `node_modules/${p}`));
async function bundle(options) {
  const { metafile } = await build({ ...options, metafile: true });
  for (const output of Object.values(metafile.outputs)) {
    for (const [file, { bytesInOutput }] of Object.entries(output.inputs)) {
      const dir = /^(.*node_modules\/(?:@[^/]+\/)?[^/]+)\//.exec(file)?.[1];
      if (dir && bytesInOutput > 0) packages.add(dir);
    }
  }
}

// Start clean, so files dropped from the build don't linger in packages. (dist/xaml-server is dotnet's.)
for (const f of ['extension.js', 'extension.js.map', 'obsidian', 'pi', 'pdf']) rmSync(`dist/${f}`, { recursive: true, force: true });

await bundle({
  entryPoints: ['src/extension.ts'],
  bundle: true,
  outfile: 'dist/extension.js',
  external: ['vscode'],
  platform: 'node',
  target: 'node18',
  format: 'cjs',
  sourcemap: true,
  plugins: [privateAddon],
});

// Obsidian editing view (CodeMirror 6 Live Preview), bundled for the webview.
await bundle({
  entryPoints: ['webview/obsidian/editor.ts'],
  bundle: true,
  outfile: 'dist/obsidian/editor.js',
  platform: 'browser',
  target: 'es2022',
  format: 'iife',
  minify: true,
  sourcemap: false,
  plugins: [privateAddon],
  loader: { '.css': 'text' },
});

// Pi chat webview (markdown-it + highlight.js bundled) and the codicon font it uses.
await bundle({
  entryPoints: ['webview/pi/chat.ts'],
  bundle: true,
  outfile: 'dist/pi/chat.js',
  platform: 'browser',
  target: 'es2022',
  format: 'iife',
  minify: true,
  sourcemap: false,
});
mkdirSync('dist/pi', { recursive: true });
for (const f of ['codicon.css', 'codicon.ttf']) cpSync(`node_modules/@vscode/codicons/dist/${f}`, `dist/pi/${f}`);

// PDF viewer webview (pdf.js bundled), plus pdf.js's worker and the data it fetches at runtime:
// CMaps for CJK text, the 14 standard fonts, and wasm image decoders. The legacy build carries
// polyfills: the modern one needs a newer Chromium than the oldest VS Code we support.
const pdfjs = 'node_modules/pdfjs-dist';
await bundle({
  entryPoints: ['webview/pdf/viewer.ts'],
  bundle: true,
  outfile: 'dist/pdf/viewer.js',
  platform: 'browser',
  target: 'es2022',
  format: 'iife',
  minify: true,
  sourcemap: false,
  alias: { 'pdfjs-dist': path.resolve(pdfjs, 'legacy/build/pdf.mjs') },
  logOverride: { 'empty-import-meta': 'silent' }, // only on pdf.js's Node.js code path
});
cpSync(`${pdfjs}/legacy/build/pdf.worker.min.mjs`, 'dist/pdf/pdf.worker.min.mjs');
for (const d of ['cmaps', 'standard_fonts', 'wasm']) {
  // quickjs-eval runs JavaScript embedded in PDFs, which this viewer never does.
  cpSync(`${pdfjs}/${d}`, `dist/pdf/${d}`, { recursive: true, filter: (f) => !path.basename(f).startsWith('quickjs') });
}
for (const f of ['codicon.css', 'codicon.ttf']) cpSync(`node_modules/@vscode/codicons/dist/${f}`, `dist/pdf/${f}`);

// Obsidian reader webview assets: KaTeX's stylesheet + fonts, and Mermaid (loaded on demand).
mkdirSync('dist/obsidian/katex', { recursive: true });
cpSync('node_modules/katex/dist/katex.min.css', 'dist/obsidian/katex/katex.min.css');
cpSync('node_modules/katex/dist/fonts', 'dist/obsidian/katex/fonts', { recursive: true });
cpSync('node_modules/mermaid/dist/mermaid.min.js', 'dist/obsidian/mermaid.min.js');

// Hunspell dictionaries for spell checking (read by the extension host).
for (const [lang, pkg] of [['en-GB', 'dictionary-en-gb'], ['en-US', 'dictionary-en']]) {
  mkdirSync(`dist/obsidian/dict/${lang}`, { recursive: true });
  for (const f of ['index.aff', 'index.dic', 'license']) cpSync(`node_modules/${pkg}/${f}`, `dist/obsidian/dict/${lang}/${f}`);
}

writeFileSync('dist/npm-packages.json', JSON.stringify([...packages].sort(), null, 1));
