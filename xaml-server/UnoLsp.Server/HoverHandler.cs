using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.Hover;
using UnoLsp.Parsing;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/hover</c> for the "xaml" language. A thin adapter: every decision about what
/// (if anything) is worth explaining lives in <see cref="HoverBuilder"/>, which is pure and
/// therefore testable without an LSP harness - this class only maps a protocol position to a
/// document offset and a <see cref="HoverResult"/> back to the protocol's Markdown shape.
///
/// Wrapped in try/catch like every other handler here, and for a sharper reason than most: a
/// hover request fires on mouse movement, dozens of times a minute, and a failed one surfaces in
/// VS Code as an error toast. A null hover (no popup) is always the better failure.
/// </summary>
public sealed class HoverHandler : HoverHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly WorkspaceIndexerHost _workspace;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public HoverHandler(
        DocumentStore store, WorkspaceIndexerHost workspace, ILanguageServerFacade? server = null)
    {
        _store = store;
        _workspace = workspace;
        _server = server;
    }

    public override Task<Hover?> Handle(HoverParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult<Hover?>(null);
            }

            int offset = CompletionHandler.ToOffset(document.Text, request.Position);

            // Null when the workspace hasn't finished indexing, or the document lives outside every
            // known project: HoverBuilder then answers only for markup extensions, whose
            // descriptions are a static table.
            var project = _workspace.ContextFor(request.TextDocument.Uri.GetFileSystemPath());

            var result = HoverBuilder.Build(XamlDocument.Parse(document.Text), offset, project);
            if (result is null)
            {
                return Task.FromResult<Hover?>(null);
            }

            return Task.FromResult<Hover?>(new Hover
            {
                Contents = new MarkedStringsOrMarkupContent(
                    new MarkupContent { Kind = MarkupKind.Markdown, Value = result.Markdown }),
                Range = DiagnosticsPublisher.ToRange(document.Text, result.Span),
            });
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/hover", ex);
            return Task.FromResult<Hover?>(null);
        }
    }

    protected override HoverRegistrationOptions CreateRegistrationOptions(
        HoverCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
        };
}
