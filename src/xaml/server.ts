import * as path from 'path';
import * as vscode from 'vscode';
import { LanguageClient, LanguageClientOptions, ServerOptions, TransportKind } from 'vscode-languageclient/node';

export function createClient(context: vscode.ExtensionContext, dotnetPath: string): LanguageClient {
  const serverDll = context.asAbsolutePath(path.join('dist', 'xaml-server', 'UnoLsp.Server.dll'));
  const serverOptions: ServerOptions = {
    run: { command: dotnetPath, args: [serverDll], transport: TransportKind.stdio },
    debug: { command: dotnetPath, args: [serverDll], transport: TransportKind.stdio },
  };
  const clientOptions: LanguageClientOptions = {
    documentSelector: [{ language: 'xaml' }],
    synchronize: { configurationSection: 'rt4vsc.xaml' },
  };
  return new LanguageClient('rt4vsc.xaml', 'RT4VSC: XAML', serverOptions, clientOptions);
}
