import { execFile } from 'child_process';
import * as os from 'os';
import * as path from 'path';

/**
 * The language server targets net8.0 with `RollForward=LatestMajor`, so anything from .NET 8 up
 * runs it and anything below cannot. Kept here next to the check that enforces it.
 */
export const MINIMUM_DOTNET_MAJOR = 8;

/**
 * The major version out of `dotnet --version` output ("8.0.404", "10.0.100-preview.3.25201.16"),
 * or `undefined` when the text is not a version at all.
 *
 * Exported separately from {@link isSupportedDotnetVersion} so the parsing has a test of its own,
 * and kept in this module precisely because nothing here imports `vscode` - the unit tests load
 * the compiled output directly, outside any extension host.
 */
export function parseDotnetMajorVersion(stdout: string): number | undefined {
  const firstLine = (stdout ?? '').split(/\r?\n/).map(line => line.trim()).find(line => line.length > 0);
  if (!firstLine) {
    return undefined;
  }
  const match = /^(\d+)\./.exec(firstLine);
  return match ? Number(match[1]) : undefined;
}

/**
 * Whether the reported version is one the server can run on.
 *
 * Unparseable output counts as SUPPORTED. `dotnet --version` is not a stable contract - a future
 * release, a localized diagnostic banner printed ahead of the number, or a wrapper script could
 * all produce text this regex does not recognize, and refusing to start the server over text we
 * failed to read would turn every such case into a hard loss of every language feature. Being
 * wrong the other way costs a startup failure the user can see and act on, so the ambiguous case
 * resolves toward trying.
 */
export function isSupportedDotnetVersion(stdout: string): boolean {
  const major = parseDotnetMajorVersion(stdout);
  return major === undefined || major >= MINIMUM_DOTNET_MAJOR;
}

/**
 * The absolute paths to try, in order, when `dotnet` is not on the PATH - or the one that is
 * predates .NET 8. VS Code's own process often inherits a thinner PATH than the user's shell
 * (launched from the Dock/Finder on macOS, or from a shortcut on Windows), so "not on PATH" is
 * routinely true of machines that plainly have .NET installed.
 *
 * `DOTNET_ROOT` comes first: it is the user's explicit choice, and the variable every .NET host
 * honors. Then the places the official installers and package managers put it - the Microsoft
 * .pkg (`/usr/local/share/dotnet`) and Homebrew (`/opt/homebrew/bin`) on macOS; distro packages
 * (`/usr/share/dotnet` on Ubuntu/Microsoft feeds, `/usr/lib/dotnet` on Debian/Fedora) on Linux;
 * the MSI (`%ProgramFiles%\dotnet`) and per-user installer (`%LOCALAPPDATA%\Microsoft\dotnet`) on
 * Windows; and `~/.dotnet`, the dotnet-install script's default, on every non-Windows platform.
 * A platform that is none of the three (BSDs, and anything else Node names differently) uses the
 * Linux list - dotnet-install and the distro conventions are the closest fit.
 *
 * Pure: nothing is probed here, which is what makes the ordering unit-testable on any host. An
 * entry is emitted only when every environment value it needs is present, duplicates keep their
 * first position, and the bare `dotnet` PATH probe is the caller's, not this list's. Paths are
 * joined with the TARGET platform's separator, so a test for win32 reads the same on a Mac.
 */
export function candidateDotnetPaths(
  platform: string,
  env: Readonly<Record<string, string | undefined>>,
  homeDir: string | undefined,
): string[] {
  const isWindows = platform === 'win32';
  const join = isWindows ? path.win32.join : path.posix.join;
  const executable = isWindows ? 'dotnet.exe' : 'dotnet';

  const candidates: string[] = [];
  const add = (...segments: Array<string | undefined>) => {
    if (segments.some(segment => segment === undefined || segment.length === 0)) {
      return;
    }
    const candidate = join(...(segments as string[]), executable);
    if (!candidates.includes(candidate)) {
      candidates.push(candidate);
    }
  };

  add(env.DOTNET_ROOT);

  if (platform === 'darwin') {
    add('/usr/local/share/dotnet');
    add('/opt/homebrew/bin');
    add(homeDir, '.dotnet');
  } else if (isWindows) {
    add(env.ProgramFiles, 'dotnet');
    add(env.LOCALAPPDATA, 'Microsoft', 'dotnet');
  } else {
    add('/usr/share/dotnet');
    add('/usr/lib/dotnet');
    add(homeDir, '.dotnet');
  }

  return candidates;
}

/**
 * Runs `<command> --version` and resolves to whether it both ran and reported a version the
 * server can use. A missing file, a non-executable, a hang past the timeout, and a too-old
 * runtime all resolve to `false` - the caller only needs "usable or not" to move on.
 */
function probeDotnet(command: string): Promise<boolean> {
  return new Promise((resolve) => {
    execFile(command, ['--version'], { timeout: 10000 }, (err, stdout) =>
      resolve(!err && isSupportedDotnetVersion(stdout)));
  });
}

/**
 * Resolves to the command to launch the server with - the bare `dotnet` when the one on the PATH
 * is usable, otherwise the first usable absolute path from {@link candidateDotnetPaths} - or
 * `undefined` when none of them is: either because .NET isn't installed anywhere we look, or
 * because every copy that is predates .NET 8. The caller treats both the same way: the degraded,
 * client-only mode.
 */
export async function findDotnet(): Promise<string | undefined> {
  if (await probeDotnet('dotnet')) {
    return 'dotnet';
  }
  for (const candidate of candidateDotnetPaths(process.platform, process.env, os.homedir())) {
    if (await probeDotnet(candidate)) {
      return candidate;
    }
  }
  return undefined;
}
