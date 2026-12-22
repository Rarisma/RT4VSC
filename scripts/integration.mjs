// Integration tests in a real VS Code: node scripts/integration.mjs [xaml] [obsidian] [pdf] [disabled]
// Builds once, then runs the suites, each with its own VS Code profile.
// VSCODE_TEST_VERSION picks the VS Code (e.g. 1.106.0, the oldest supported); default: latest stable.
import { downloadAndUnzipVSCode } from '@vscode/test-electron';
import { spawn } from 'node:child_process';

const ALL = ['xaml', 'obsidian', 'pdf', 'disabled'];
const suites = process.argv.slice(2).length ? process.argv.slice(2) : ALL;
for (const s of suites) if (!ALL.includes(s)) throw new Error(`Unknown suite "${s}" (${ALL.join(', ')})`);

const node = (args, env = {}) =>
  new Promise((resolve) => {
    const childEnv = { ...process.env, ...env };
    delete childEnv.ELECTRON_RUN_AS_NODE; // set when node is VS Code's own; it would stop VS Code from starting
    const p = spawn(process.execPath, args, { env: childEnv });
    let output = '';
    p.stdout.on('data', (d) => (output += d));
    p.stderr.on('data', (d) => (output += d));
    p.on('close', (code) => resolve({ code: code ?? 1, output }));
  });
const all = async (label, jobs) => {
  const results = await Promise.all(jobs);
  for (const r of results) if (r.code) throw new Error(`${label} failed\n${r.output}`);
};

const tsc = 'node_modules/typescript/bin/tsc';
await all('Build', [node(['esbuild.mjs']), ...suites.map((s) => node([tsc, '-p', `test/${s}/integration/tsconfig.json`]))]);
await downloadAndUnzipVSCode(process.env.VSCODE_TEST_VERSION); // once, before the suites all ask for it

// The markdown suite presses undo, which goes to the focused window, so it has the screen to itself.
const results = [];
for (const group of [suites.filter((s) => s === 'obsidian'), suites.filter((s) => s !== 'obsidian')]) {
  results.push(
    ...(await Promise.all(
      group.map(async (s) => ({ suite: s, ...(await node([`test/${s}/integration/out/runTests.js`], { RT4VSC_TEST_PROFILE: `.vscode-test/user-data-${s}` })) })),
    )),
  );
}
for (const { suite, code, output } of results) console.log(`\n===== ${suite}: ${code ? 'FAILED' : 'passed'}\n${output}`);
process.exitCode = results.some((r) => r.code) ? 1 : 0;
