using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.Navigation;
using UnoLsp.Parsing;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/definition</c> for the "xaml" language. A thin adapter, exactly like
/// <see cref="HoverHandler"/>: every navigation rule lives in <see cref="DefinitionResolver"/>,
/// which is pure and therefore testable without an LSP harness - this class only maps a protocol
/// position to a document offset and a <see cref="NavTarget"/> back to the protocol's
/// <see cref="LocationOrLocationLinks"/> shape.
///
/// Wrapped in try/catch like every other handler here: a failed request surfaces to the user as
/// an error toast, and "nowhere to jump" is always the better failure than that.
/// </summary>
public sealed class DefinitionHandler : DefinitionHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly WorkspaceIndexerHost _workspace;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public DefinitionHandler(
        DocumentStore store, WorkspaceIndexerHost workspace, ILanguageServerFacade? server = null)
    {
        _store = store;
        _workspace = workspace;
        _server = server;
    }

    public override Task<LocationOrLocationLinks?> Handle(DefinitionParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult<LocationOrLocationLinks?>(new LocationOrLocationLinks());
            }

            // Null when the workspace hasn't finished indexing, or the document sits outside every
            // known project: DefinitionResolver needs a project (its contract takes a non-nullable
            // one), so there is nothing to resolve without it.
            var project = _workspace.ContextFor(request.TextDocument.Uri.GetFileSystemPath());
            if (project is null)
            {
                return Task.FromResult<LocationOrLocationLinks?>(new LocationOrLocationLinks());
            }

            int offset = CompletionHandler.ToOffset(document.Text, request.Position);
            var target = DefinitionResolver.ResolveAt(XamlDocument.Parse(document.Text), offset, project);
            if (target is null)
            {
                return Task.FromResult<LocationOrLocationLinks?>(new LocationOrLocationLinks());
            }

            return Task.FromResult<LocationOrLocationLinks?>(new LocationOrLocationLinks(new LocationOrLocationLink[] { ToLocation(target, _server) }));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/definition", ex);
            return Task.FromResult<LocationOrLocationLinks?>(new LocationOrLocationLinks());
        }
    }

    /// <summary>
    /// A <see cref="NavTarget"/>'s offset is a position in some OTHER file - possibly not open in
    /// the editor at all - so converting it to an LSP <c>Range</c> needs that file's own text.
    /// Re-reading it from disk on demand is an accepted v1 cost (these
    /// files are small, and this only ever runs for an explicit F12/Find-References request).
    /// A zero-length range at the offset: none of the navigable data (resource/name/member
    /// offsets) carries an end position, only a start - the same reason
    /// <see cref="DocumentSymbolBuilder"/>'s own selection spans are the only spans with real
    /// width in this codebase.
    /// </summary>
    internal static Location ToLocation(NavTarget target, ILanguageServerFacade? server = null)
    {
        string text;
        try
        {
            text = File.ReadAllText(target.FilePath);
        }
        catch (Exception ex)
        {
            ServerLog.Error(server, "reading navigation target " + target.FilePath, ex);

            // The target file vanished or became unreadable between when the index recorded it
            // and now - still return a Location (pointing at 0,0) rather than dropping this
            // result entirely; the caller may be assembling several results (References) and one
            // bad file must not cost the rest.
            text = string.Empty;
        }

        var range = DiagnosticsPublisher.ToRange(text, new Span(target.Offset, 0));
        return new Location { Uri = DocumentUri.FromFileSystemPath(target.FilePath), Range = range };
    }

    protected override DefinitionRegistrationOptions CreateRegistrationOptions(
        DefinitionCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
        };
}
