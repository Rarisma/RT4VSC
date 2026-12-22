// The optional private add-on (private/, git-ignored; see CONTRIBUTING.md). Builds include it when the
// folder is there, unless run with --public. Without it, the add-on imports resolve to an empty module.
import { existsSync } from 'node:fs';
import path from 'node:path';

const root = path.resolve(import.meta.dirname, '..');
export const withPrivate = existsSync(path.join(root, 'private/host/index.ts')) && !process.argv.includes('--public');

export const privateAddon = {
  name: 'private-addon',
  setup(build) {
    build.onResolve({ filter: /^rt4vsc-private\// }, ({ path: id }) =>
      withPrivate
        ? { path: path.join(root, 'private', id.slice('rt4vsc-private/'.length), 'index.ts') }
        : { path: id, namespace: 'no-private-addon' },
    );
    build.onLoad({ filter: /.*/, namespace: 'no-private-addon' }, () => ({ contents: 'export default undefined;' }));
  },
};
