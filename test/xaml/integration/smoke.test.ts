import * as assert from 'assert';
import * as vscode from 'vscode';

function labelText(item: vscode.CompletionItem): string {
  return typeof item.label === 'string' ? item.label : item.label.label;
}

suite('smoke', () => {
  test('activates and serves completion + symbols', async function () {
    this.timeout(60000);
    const doc = await vscode.workspace.openTextDocument(
      vscode.Uri.joinPath(vscode.workspace.workspaceFolders![0].uri, 'MainPage.xaml'));
    await vscode.window.showTextDocument(doc);
    await new Promise(r => setTimeout(r, 8000)); // server start + index

    // Why (4, 87), when columns 8 and 88 look just as good:
    //
    // MainPage.xaml's line 4 (0-based) is:
    //   "  <Grid><TextBlock x:Name=\"Title\" Text=\"{StaticResource AccentBrush}\" /><controls:Badge Label=\"new\" /></Grid>"
    // Column 8 sits exactly on the boundary between "<Grid>" and "<TextBlock" - the XAML context
    // resolver's forward scan hasn't consumed that '<' yet at that offset, so it classifies as
    // plain element CONTENT (XamlContextKind.Text), which the completion engine always answers
    // with an empty list (see CompletionEngine.GetCompletions's `_ => None` arm) - asserting
    // items.length > 0 there would never pass, regardless of server/project state.
    //
    // "<controls:Badge" starts at column 72; its tag name "controls:Badge" is 14 characters, so
    // XamlContextResolver's InTag scan puts nameEnd at 73 + 14 = 87 - the offset immediately
    // after the 'e' of "Badge" and before the space that precedes "Label=". InTag takes the
    // ElementName branch on `offset <= nameEnd`, so column 87 is the LAST column still inside the
    // tag name; column 88 is one past it and falls through to
    // the "past the tag name" branch instead, which classifies as AttributeName. AttributeNames()
    // unconditionally appends the universal x: directives (x:Name/x:Key/x:Uid/x:Load) and
    // "xmlns:" to whatever it resolves from the element's type - so at column 88 the list is
    // non-empty EVEN IF project/type resolution fails outright, which would have made the
    // items.length > 0 assertion pass for the wrong reason and prove nothing about metadata
    // resolution.
    //
    // Column 87, by contrast, is XamlContextKind.ElementName with typed prefix "controls". That
    // resolves against the document's own `xmlns:controls="using:Mini.App.Controls"` declaration
    // to the miniproject's own Badge control (Controls/Badge.cs, "class Badge : Control") - a
    // source type, found via SourceIndex with NO NuGet restore required (see
    // ProjectContext.ResolveXmlNamespace / IsControlCandidate's catalog-less well-known-suffix
    // fallback). The assertion below pins that specific claim by name (not just non-emptiness),
    // so it can only pass if that source-type resolution path actually ran and worked - and stays
    // deterministic in CI, where the fixture project is never restored.
    const completions = await vscode.commands.executeCommand<vscode.CompletionList>(
      'vscode.executeCompletionItemProvider', doc.uri, new vscode.Position(4, 87));
    assert.ok(completions, 'expected a completion list');
    assert.ok(completions.items.length > 0, 'expected completions');
    assert.ok(
      completions.items.some(item => labelText(item) === 'Badge'),
      'expected the source-only Badge control (resolved via the catalog-less fallback, no ' +
      'restore required) among the element-name completions');

    const symbols = await vscode.commands.executeCommand<vscode.DocumentSymbol[]>(
      'vscode.executeDocumentSymbolProvider', doc.uri);
    assert.ok(symbols && symbols.length > 0, 'expected document symbols');
  });

  // RT4VSC renamed the settings from unoXaml.* to rt4vsc.xaml.*; the server reads them from the
  // client's synced configuration section. Prove the new name reaches it: the same document
  // formats differently depending on the attribute-wrapping threshold.
  test('rt4vsc.xaml.format.* settings reach the language server', async function () {
    this.timeout(60000);
    const doc = await vscode.workspace.openTextDocument(
      vscode.Uri.joinPath(vscode.workspace.workspaceFolders![0].uri, 'MainPage.xaml'));
    await vscode.window.showTextDocument(doc);
    const cfg = vscode.workspace.getConfiguration('rt4vsc.xaml');

    const formatWith = async (threshold: number): Promise<string> => {
      await cfg.update('format.attributesPerLineThreshold', threshold, vscode.ConfigurationTarget.Global);
      await new Promise(r => setTimeout(r, 1500)); // didChangeConfiguration round trip
      const edits = await vscode.commands.executeCommand<vscode.TextEdit[]>(
        'vscode.executeFormatDocumentProvider', doc.uri, { tabSize: 2, insertSpaces: true });
      // Apply the edits to a copy of the text, last-first so earlier offsets stay valid.
      let text = doc.getText();
      for (const e of [...(edits ?? [])].sort((a, b) => doc.offsetAt(b.range.start) - doc.offsetAt(a.range.start))) {
        text = text.slice(0, doc.offsetAt(e.range.start)) + e.newText + text.slice(doc.offsetAt(e.range.end));
      }
      return text;
    };

    try {
      const wide = await formatWith(10);
      const narrow = await formatWith(1);
      const textBlockLines = (t: string) => t.split(/\r?\n/).filter(l => /x:Name="Title"|Text="\{StaticResource/.test(l));
      assert.equal(textBlockLines(wide).length, 1, `threshold 10 keeps TextBlock's two attributes on one line:\n${wide}`);
      assert.equal(textBlockLines(narrow).length, 2, `threshold 1 puts each TextBlock attribute on its own line:\n${narrow}`);
    } finally {
      await cfg.update('format.attributesPerLineThreshold', undefined, vscode.ConfigurationTarget.Global);
    }
  });
});
