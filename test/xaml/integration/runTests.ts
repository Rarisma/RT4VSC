import * as path from 'path';
import Mocha from 'mocha';
import { runTests } from '@vscode/test-electron';

/**
 * Doubles as both halves of the @vscode/test-electron setup, so the whole integration harness
 * fits in two files (this one + smoke.test.ts) instead of the usual
 * three (a launcher, a Mocha "suite index", and the test file itself):
 *
 * - Run directly (`node out/runTests.js`, guarded by the `require.main === module` check at the
 *   bottom): acts as the launcher. Downloads/launches a throwaway VS Code, points it at this
 *   extension via `extensionDevelopmentPath`, opens the miniproject fixture as the workspace, and
 *   tells VS Code to load THIS SAME compiled file as `extensionTestsPath`.
 * - Loaded BY VS Code's extension host as `extensionTestsPath`: only the exported `run()` below
 *   executes (the launcher's `main()` is skipped, since `require.main !== module` in that
 *   process). `run()` builds a Mocha instance, adds the compiled smoke.test.js next to this file,
 *   and resolves/rejects based on the result - the shape @vscode/test-electron requires.
 */
export function run(): Promise<void> {
  const mocha = new Mocha({ ui: 'tdd', color: true, timeout: 60000 });
  const testsRoot = __dirname;

  return new Promise((resolve, reject) => {
    mocha.addFile(path.resolve(testsRoot, 'smoke.test.js'));

    try {
      mocha.run((failures) => {
        if (failures > 0) {
          reject(new Error(`${failures} integration test(s) failed.`));
        } else {
          resolve();
        }
      });
    } catch (err) {
      reject(err);
    }
  });
}

async function main(): Promise<void> {
  // __dirname is test/integration/out at runtime (see test/integration/tsconfig.json's outDir).
  const extensionDevelopmentPath = path.resolve(__dirname, '../../../..');
  const extensionTestsPath = path.resolve(__dirname, './runTests');
  const workspacePath = path.resolve(__dirname, '../fixtures/miniproject');

  await runTests({
    version: process.env.VSCODE_TEST_VERSION, // e.g. 1.106.0, the oldest supported; default: latest stable
    extensionDevelopmentPath,
    extensionTestsPath,
    launchArgs: [workspacePath, '--disable-extensions', ...(process.env.RT4VSC_TEST_PROFILE ? [`--user-data-dir=${path.resolve(process.env.RT4VSC_TEST_PROFILE)}`] : [])],
  });
}

if (require.main === module) {
  main().catch((err) => {
    console.error('Integration test run failed:', err);
    process.exit(1);
  });
}
