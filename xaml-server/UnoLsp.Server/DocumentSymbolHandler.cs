using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.Symbols;
using UnoLsp.Parsing;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/documentSymbol</c> for the "xaml" language: powers VS Code's Outline view and
/// editor breadcrumbs. Always returns hierarchical <c>DocumentSymbol</c>s (never the flat, legacy
/// <c>SymbolInformation</c> shape) - built from <see cref="DocumentSymbolBuilder"/>'s recursive
/// <see cref="XamlSymbol"/> tree, which already mirrors the document's element nesting.
///
/// Object elements (<c>Grid</c>, <c>TextBlock</c>, ...) map to <see cref="SymbolKind.Object"/>;
/// property elements (<c>Grid.RowDefinitions</c>) map to <see cref="SymbolKind.Property"/> - told
/// apart the same way <c>WellFormednessAnalyzer</c> and <c>DocumentSymbolBuilder</c>
/// itself already do: a '.' in the element's local name (after stripping any prefix).
///
/// Wrapped in try/catch like every other handler in this server: a bad request, an unopened URI,
/// or a builder bug over unusual markup must never crash the LSP process - it degrades to an
/// empty outline instead of taking down diagnostics/hover/completion for every other document.
/// </summary>
public sealed class DocumentSymbolHandler : DocumentSymbolHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public DocumentSymbolHandler(DocumentStore store, ILanguageServerFacade? server = null)
    {
        _store = store;
        _server = server;
    }

    public override Task<SymbolInformationOrDocumentSymbolContainer?> Handle(
        DocumentSymbolParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult<SymbolInformationOrDocumentSymbolContainer?>(
                    new SymbolInformationOrDocumentSymbolContainer());
            }

            var xamlDocument = XamlDocument.Parse(document.Text);
            var symbols = DocumentSymbolBuilder.Build(xamlDocument);

            var result = new SymbolInformationOrDocumentSymbolContainer(
                symbols.Select(s => (SymbolInformationOrDocumentSymbol)ToDocumentSymbol(document.Text, s)));

            return Task.FromResult<SymbolInformationOrDocumentSymbolContainer?>(result);
        }
        catch (Exception ex)
        {
            // Swallow (but log): a bad request or an unexpected document shape must not take the
            // server down - fall back to an empty outline instead.
            ServerLog.Error(_server, "textDocument/documentSymbol", ex);
            return Task.FromResult<SymbolInformationOrDocumentSymbolContainer?>(
                new SymbolInformationOrDocumentSymbolContainer());
        }
    }

    private static DocumentSymbol ToDocumentSymbol(string text, XamlSymbol symbol) => new()
    {
        Name = symbol.Name,
        Detail = symbol.Detail,
        Kind = IsPropertyElement(symbol.Name) ? SymbolKind.Property : SymbolKind.Object,
        Range = DiagnosticsPublisher.ToRange(text, symbol.Span),
        SelectionRange = DiagnosticsPublisher.ToRange(text, symbol.SelectionSpan),
        Children = symbol.Children.Select(c => ToDocumentSymbol(text, c)).ToList(),
    };

    // "Grid.RowDefinitions" -> property element; "controls:Grid.RowDefinitions" -> still a
    // property element (the '.' lives in the LOCAL name, after any "prefix:"); "TextBlock" or
    // "x:Name"-less "controls:Button" -> ordinary object element.
    private static bool IsPropertyElement(string name)
    {
        int colon = name.IndexOf(':');
        string localName = colon >= 0 ? name[(colon + 1)..] : name;
        return localName.Contains('.');
    }

    protected override DocumentSymbolRegistrationOptions CreateRegistrationOptions(
        DocumentSymbolCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
        };
}
