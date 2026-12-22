// The programs RT4VSC uses but doesn't ship, what each one enables, and how to install it on each
// system. Pure (no vscode import) so it can be unit tested.

import type { Feature } from '../features';

export type Os = 'darwin' | 'linux' | 'win32';

export interface Install {
  /** A command to type into a terminal. */
  command?: string;
  /** A page to read instead, where there's no one-line install. */
  url?: string;
}

export interface Tool {
  id: 'pandoc' | 'pdfEngine' | 'tmux' | 'pi' | 'dotnet';
  name: string;
  /** The feature that uses it; not listed when that's off. */
  feature: Feature;
  /** What it switches on, for "Missing: ..." lines. */
  enables: string;
  /** Argument that prints the version. */
  versionFlag?: string;
  install: Partial<Record<Os, Install>>;
}

export const TOOLS: Tool[] = [
  {
    id: 'pandoc',
    feature: 'markdown',
    name: 'Pandoc',
    enables: 'Export Note to Word, OpenDocument, LaTeX and PDF',
    versionFlag: '--version',
    install: {
      darwin: { command: 'brew install pandoc' },
      linux: { command: 'sudo apt install pandoc' },
      win32: { command: 'winget install JohnMacFarlane.Pandoc' },
    },
  },
  {
    id: 'pdfEngine',
    feature: 'markdown',
    name: 'PDF engine',
    enables: 'Export Note to PDF (xelatex, lualatex, tectonic, pdflatex or typst)',
    install: {
      darwin: { command: 'brew install tectonic' },
      linux: { command: 'sudo apt install texlive-xetex' },
      win32: { command: 'winget install MiKTeX.MiKTeX' },
    },
  },
  {
    id: 'tmux',
    feature: 'tmux',
    name: 'tmux',
    enables: 'tmux sessions in the status bar',
    versionFlag: '-V',
    install: {
      darwin: { command: 'brew install tmux' },
      linux: { command: 'sudo apt install tmux' },
    },
  },
  {
    id: 'pi',
    feature: 'pi',
    name: 'Pi',
    enables: 'the Pi coding agent chat',
    install: { darwin: { url: 'https://pi.dev' }, linux: { url: 'https://pi.dev' }, win32: { url: 'https://pi.dev' } },
  },
  {
    id: 'dotnet',
    feature: 'xaml',
    name: '.NET 8 or later',
    enables: 'XAML completion, errors and navigation (highlighting works without it)',
    versionFlag: '--version',
    install: {
      darwin: { command: 'brew install --cask dotnet-sdk' },
      linux: { url: 'https://learn.microsoft.com/dotnet/core/install/linux' },
      win32: { command: 'winget install Microsoft.DotNet.SDK.8' },
    },
  },
];

/** How to install a tool here; undefined where it doesn't apply (tmux on Windows). */
export function installFor(tool: Tool, os: string): Install | undefined {
  return tool.install[os as Os];
}

/** The version number in a program's --version output ("pandoc 3.6.1" -> "3.6.1"). */
export function versionOf(stdout: string): string | undefined {
  const first = stdout.split('\n').find((l) => l.trim()) ?? '';
  return /\d+(?:\.\d+)+[a-z]?/i.exec(first)?.[0];
}
