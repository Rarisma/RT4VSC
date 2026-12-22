import { test } from 'node:test';
import assert from 'node:assert/strict';

// Imports the tsc-compiled CommonJS output (see package.json's "test:unit" script). dotnet.ts
// imports only node's own `child_process`/`os`/`path`, never `vscode`, so loading it here -
// outside any extension host - is safe; only the pure functions below are exercised, nothing
// is spawned.
import {
  MINIMUM_DOTNET_MAJOR,
  parseDotnetMajorVersion,
  isSupportedDotnetVersion,
  candidateDotnetPaths,
} from '../../../out/xaml/dotnet.js';

test('the enforced minimum is .NET 8, matching the server target framework', () => {
  assert.equal(MINIMUM_DOTNET_MAJOR, 8);
});

test('parseDotnetMajorVersion reads the major out of a release version', () => {
  assert.equal(parseDotnetMajorVersion('8.0.404'), 8);
  assert.equal(parseDotnetMajorVersion('9.0.100'), 9);
  assert.equal(parseDotnetMajorVersion('6.0.428'), 6);
  assert.equal(parseDotnetMajorVersion('10.0.100'), 10);
});

test('parseDotnetMajorVersion reads the major out of a preview version', () => {
  assert.equal(parseDotnetMajorVersion('10.0.100-preview.3.25201.16'), 10);
  assert.equal(parseDotnetMajorVersion('8.0.100-rc.2.23502.2'), 8);
});

test('parseDotnetMajorVersion tolerates the trailing newline and padding of real stdout', () => {
  assert.equal(parseDotnetMajorVersion('8.0.404\n'), 8);
  assert.equal(parseDotnetMajorVersion('\r\n  8.0.404  \r\n'), 8);
});

test('parseDotnetMajorVersion returns undefined for text that is not a version', () => {
  assert.equal(parseDotnetMajorVersion(''), undefined);
  assert.equal(parseDotnetMajorVersion('   \n\n  '), undefined);
  assert.equal(parseDotnetMajorVersion('not a version at all'), undefined);
  assert.equal(parseDotnetMajorVersion('8'), undefined); // no dot: not a version string
  assert.equal(parseDotnetMajorVersion(undefined), undefined);
});

test('isSupportedDotnetVersion accepts the minimum and everything above it', () => {
  assert.equal(isSupportedDotnetVersion('8.0.404'), true);
  assert.equal(isSupportedDotnetVersion('9.0.100'), true);
  assert.equal(isSupportedDotnetVersion('10.0.100-preview.3.25201.16'), true);
});

test('isSupportedDotnetVersion rejects a runtime older than the server target', () => {
  assert.equal(isSupportedDotnetVersion('6.0.428'), false);
  assert.equal(isSupportedDotnetVersion('7.0.410'), false);
  assert.equal(isSupportedDotnetVersion('3.1.426'), false);
});

// Documented behavior, not an accident: text we cannot parse must not cost the user every
// language feature. See isSupportedDotnetVersion's doc comment.
test('isSupportedDotnetVersion treats unparseable output as supported', () => {
  assert.equal(isSupportedDotnetVersion(''), true);
  assert.equal(isSupportedDotnetVersion('something unexpected'), true);
});

// ---- candidateDotnetPaths: the fallback search list when `dotnet` is not on the PATH ---------

test('candidateDotnetPaths on macOS lists the .pkg, Homebrew and dotnet-install locations in order', () => {
  assert.deepEqual(candidateDotnetPaths('darwin', {}, '/Users/me'), [
    '/usr/local/share/dotnet/dotnet',
    '/opt/homebrew/bin/dotnet',
    '/Users/me/.dotnet/dotnet',
  ]);
});

test('candidateDotnetPaths on Linux lists the distro package and dotnet-install locations in order', () => {
  assert.deepEqual(candidateDotnetPaths('linux', {}, '/home/me'), [
    '/usr/share/dotnet/dotnet',
    '/usr/lib/dotnet/dotnet',
    '/home/me/.dotnet/dotnet',
  ]);
});

test('candidateDotnetPaths on Windows lists the MSI and per-user installer locations, as dotnet.exe', () => {
  const env = { ProgramFiles: 'C:\\Program Files', LOCALAPPDATA: 'C:\\Users\\me\\AppData\\Local' };
  assert.deepEqual(candidateDotnetPaths('win32', env, 'C:\\Users\\me'), [
    'C:\\Program Files\\dotnet\\dotnet.exe',
    'C:\\Users\\me\\AppData\\Local\\Microsoft\\dotnet\\dotnet.exe',
  ]);
});

test('candidateDotnetPaths puts DOTNET_ROOT ahead of every well-known location', () => {
  assert.deepEqual(candidateDotnetPaths('darwin', { DOTNET_ROOT: '/opt/dotnet' }, '/Users/me'), [
    '/opt/dotnet/dotnet',
    '/usr/local/share/dotnet/dotnet',
    '/opt/homebrew/bin/dotnet',
    '/Users/me/.dotnet/dotnet',
  ]);
  assert.deepEqual(candidateDotnetPaths('linux', { DOTNET_ROOT: '/opt/dotnet' }, '/home/me'), [
    '/opt/dotnet/dotnet',
    '/usr/share/dotnet/dotnet',
    '/usr/lib/dotnet/dotnet',
    '/home/me/.dotnet/dotnet',
  ]);
  assert.deepEqual(
    candidateDotnetPaths('win32', { DOTNET_ROOT: 'D:\\sdk\\dotnet', ProgramFiles: 'C:\\Program Files' }, 'C:\\Users\\me'),
    ['D:\\sdk\\dotnet\\dotnet.exe', 'C:\\Program Files\\dotnet\\dotnet.exe'],
  );
});

test('candidateDotnetPaths tolerates a trailing separator on DOTNET_ROOT', () => {
  assert.equal(candidateDotnetPaths('linux', { DOTNET_ROOT: '/opt/dotnet/' }, '/home/me')[0], '/opt/dotnet/dotnet');
  assert.equal(
    candidateDotnetPaths('win32', { DOTNET_ROOT: 'D:\\sdk\\dotnet\\' }, 'C:\\Users\\me')[0],
    'D:\\sdk\\dotnet\\dotnet.exe',
  );
});

test('candidateDotnetPaths ignores an empty DOTNET_ROOT', () => {
  assert.deepEqual(candidateDotnetPaths('linux', { DOTNET_ROOT: '' }, '/home/me'), [
    '/usr/share/dotnet/dotnet',
    '/usr/lib/dotnet/dotnet',
    '/home/me/.dotnet/dotnet',
  ]);
});

test('candidateDotnetPaths does not repeat a DOTNET_ROOT that IS a well-known location', () => {
  const paths = candidateDotnetPaths('darwin', { DOTNET_ROOT: '/usr/local/share/dotnet' }, '/Users/me');
  assert.deepEqual(paths, ['/usr/local/share/dotnet/dotnet', '/opt/homebrew/bin/dotnet', '/Users/me/.dotnet/dotnet']);
});

test('candidateDotnetPaths drops the Windows entries whose environment variable is missing', () => {
  assert.deepEqual(candidateDotnetPaths('win32', { ProgramFiles: 'C:\\Program Files' }, 'C:\\Users\\me'), [
    'C:\\Program Files\\dotnet\\dotnet.exe',
  ]);
  assert.deepEqual(candidateDotnetPaths('win32', { LOCALAPPDATA: 'C:\\Users\\me\\AppData\\Local' }, 'C:\\Users\\me'), [
    'C:\\Users\\me\\AppData\\Local\\Microsoft\\dotnet\\dotnet.exe',
  ]);
  assert.deepEqual(candidateDotnetPaths('win32', {}, 'C:\\Users\\me'), []);
});

test('candidateDotnetPaths drops the ~/.dotnet entry when the home directory is unknown', () => {
  assert.deepEqual(candidateDotnetPaths('darwin', {}, undefined), ['/usr/local/share/dotnet/dotnet', '/opt/homebrew/bin/dotnet']);
  assert.deepEqual(candidateDotnetPaths('linux', {}, ''), ['/usr/share/dotnet/dotnet', '/usr/lib/dotnet/dotnet']);
});

test('candidateDotnetPaths treats an unrecognized platform like Linux', () => {
  assert.deepEqual(candidateDotnetPaths('freebsd', {}, '/home/me'), [
    '/usr/share/dotnet/dotnet',
    '/usr/lib/dotnet/dotnet',
    '/home/me/.dotnet/dotnet',
  ]);
});

// The PATH probe is findDotnet's first step, separate from this list - a bare `dotnet` here
// would re-run it and, worse, make the list's "absolute paths only" promise false.
test('candidateDotnetPaths never contains the bare dotnet command', () => {
  for (const platform of ['darwin', 'linux', 'win32']) {
    const env = { DOTNET_ROOT: '/x', ProgramFiles: 'C:\\Program Files', LOCALAPPDATA: 'C:\\L' };
    assert.ok(!candidateDotnetPaths(platform, env, '/home/me').includes('dotnet'));
  }
});
