using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.Navigation;
using UnoLsp.Parsing;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/references</c> for the "xaml" language. A thin adapter over
/// <see cref="DefinitionResolver.ReferencesAt"/>, exactly like <see cref="DefinitionHandler"/> is
/// over <see cref="DefinitionResolver.ResolveAt"/>; <see cref="DefinitionHandler.ToLocation"/> is
/// reused verbatim so the two handlers agree on how a <see cref="NavTarget"/> becomes a protocol
/// <see cref="Location"/>.
///
/// The request's own <c>context.includeDeclaration</c> flag is ignored
/// in this v1 - the declaration is always included, matching the conventional LSP default and
/// keeping this handler as simple as <see cref="DefinitionResolver.ReferencesAt"/> itself, which
/// has no way to omit it short of re-filtering its own result.
///
/// Wrapped in try/catch like every other handler here: a failed request surfaces to the user as
/// an error toast, and an empty result list is always the better failure.
/// </summary>
public sealed class ReferencesHandler : ReferencesHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly WorkspaceIndexerHost _workspace;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public ReferencesHandler(
        DocumentStore store, WorkspaceIndexerHost workspace, ILanguageServerFacade? server = null)
    {
        _store = store;
        _workspace = workspace;
        _server = server;
    }

    public override Task<LocationContainer?> Handle(ReferenceParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult<LocationContainer?>(new LocationContainer());
            }

            var project = _workspace.ContextFor(request.TextDocument.Uri.GetFileSystemPath());
            if (project is null)
            {
                return Task.FromResult<LocationContainer?>(new LocationContainer());
            }

            int offset = CompletionHandler.ToOffset(document.Text, request.Position);
            var targets = DefinitionResolver.ReferencesAt(XamlDocument.Parse(document.Text), offset, project);

            return Task.FromResult<LocationContainer?>(new LocationContainer(targets.Select(target => DefinitionHandler.ToLocation(target, _server))));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/references", ex);
            return Task.FromResult<LocationContainer?>(new LocationContainer());
        }
    }

    protected override ReferenceRegistrationOptions CreateRegistrationOptions(
        ReferenceCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
        };
}
