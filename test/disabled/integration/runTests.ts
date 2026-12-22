import * as path from 'path';
import Mocha from 'mocha';
import { runTests } from '@vscode/test-electron';

// Same two-in-one launcher/suite shape as test/xaml/integration/runTests.ts.
export function run(): Promise<void> {
  const mocha = new Mocha({ ui: 'tdd', color: true, timeout: 30000 });
  mocha.addFile(path.resolve(__dirname, 'disabled.test.js'));
  return new Promise((resolve, reject) =>
    mocha.run((failures) => (failures ? reject(new Error(`${failures} test(s) failed`)) : resolve())),
  );
}

if (require.main === module) {
  runTests({
    version: process.env.VSCODE_TEST_VERSION, // e.g. 1.106.0, the oldest supported; default: latest stable
    extensionDevelopmentPath: path.resolve(__dirname, '../../../..'),
    extensionTestsPath: path.resolve(__dirname, './runTests'),
    launchArgs: [path.resolve(__dirname, '../fixtures/workspace'), '--disable-extensions', ...(process.env.RT4VSC_TEST_PROFILE ? [`--user-data-dir=${path.resolve(process.env.RT4VSC_TEST_PROFILE)}`] : [])],
  }).catch((err) => {
    console.error(err);
    process.exit(1);
  });
}
