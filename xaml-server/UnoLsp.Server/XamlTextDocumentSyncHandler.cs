using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Server.Capabilities;

namespace UnoLsp.Server;

/// <summary>
/// Full-document sync handler for the "xaml" language only. Never touches .cs documents:
/// the registration options below scope the server to DocumentSelector.ForLanguage("xaml"),
/// so OmniSharp will not route .cs documents to this handler at all.
///
/// Every handler body is wrapped in try/catch: a malformed notification (e.g. an open/change
/// event referencing a URI the client and server have gotten out of sync on) must never crash
/// the LSP server process — later tasks depend on the server staying alive to publish
/// diagnostics and answer requests even if a single sync notification fails to apply.
/// </summary>
public sealed class XamlTextDocumentSyncHandler : TextDocumentSyncHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly DocumentEvents _events;
    private readonly WorkspaceIndexerHost _workspace;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public XamlTextDocumentSyncHandler(
        DocumentStore store,
        DocumentEvents events,
        WorkspaceIndexerHost workspace,
        ILanguageServerFacade? server = null)
    {
        _store = store;
        _events = events;
        _workspace = workspace;
        _server = server;
    }

    public override TextDocumentAttributes GetTextDocumentAttributes(DocumentUri uri) =>
        new(uri, LanguageId);

    public override Task<Unit> Handle(DidOpenTextDocumentParams request, CancellationToken cancellationToken)
    {
        try
        {
            var uri = request.TextDocument.Uri;
            var version = request.TextDocument.Version ?? 1;
            _store.Open(uri, request.TextDocument.Text, version);

            var document = _store.Get(uri);
            if (document is not null)
            {
                _events.RaiseDocumentChanged(document);
            }
        }
        catch (Exception ex)
        {
            // Swallow (but log): a bad open notification must not take the server down.
            ServerLog.Error(_server, "textDocument/didOpen", ex);
        }

        return Unit.Task;
    }

    public override Task<Unit> Handle(DidChangeTextDocumentParams request, CancellationToken cancellationToken)
    {
        try
        {
            var uri = request.TextDocument.Uri;
            // Sync kind is Full, so the last content change carries the whole document text.
            var text = request.ContentChanges.Last().Text;
            var version = request.TextDocument.Version ?? 0;
            _store.Update(uri, text, version);

            var document = _store.Get(uri);
            if (document is not null)
            {
                _events.RaiseDocumentChanged(document);
            }
        }
        catch (Exception ex)
        {
            // Swallow (but log): a bad change notification must not take the server down.
            ServerLog.Error(_server, "textDocument/didChange", ex);
        }

        return Unit.Task;
    }

    public override Task<Unit> Handle(DidSaveTextDocumentParams request, CancellationToken cancellationToken)
    {
        try
        {
            // Full sync already keeps DocumentStore current on every change, so the document
            // itself needs nothing on save. The workspace INDEX does: XamlIndex reads .xaml files
            // off disk, and only a save puts an edit there. WatchedFilesHandler's "**/*.xaml"
            // glob covers this too, but not every client reports watched-file events for a
            // document it already has open (and some batch them by seconds), so the save path is
            // wired as well - OnFileChanged is idempotent, so a double notification just rescans
            // the same file twice.
            string? path = request.TextDocument.Uri.GetFileSystemPath();
            if (!string.IsNullOrEmpty(path))
            {
                _workspace.Indexer?.OnFileChanged(path);
            }
        }
        catch (Exception ex)
        {
            // Swallow (but log): a bad save notification must not take the server down.
            ServerLog.Error(_server, "textDocument/didSave", ex);
        }

        return Unit.Task;
    }

    public override Task<Unit> Handle(DidCloseTextDocumentParams request, CancellationToken cancellationToken)
    {
        try
        {
            var uri = request.TextDocument.Uri;
            _store.Close(uri);

            // Raised AFTER the store drop, so a subscriber that looks the document up finds it
            // gone rather than half-closed. DiagnosticsPublisher listens here to cancel the
            // document's pending debounce and publish an empty list: without it, whatever was on
            // screen when the tab closed stays in the Problems panel forever, since a closed
            // document never sends another change to trigger a fresh publish.
            _events.RaiseDocumentClosed(uri);
        }
        catch (Exception ex)
        {
            // Swallow (but log): a bad close notification must not take the server down.
            ServerLog.Error(_server, "textDocument/didClose", ex);
        }

        return Unit.Task;
    }

    protected override TextDocumentSyncRegistrationOptions CreateRegistrationOptions(
        TextSynchronizationCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
            Change = TextDocumentSyncKind.Full,
        };
}
