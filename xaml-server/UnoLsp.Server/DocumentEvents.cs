using OmniSharp.Extensions.LanguageServer.Protocol;

namespace UnoLsp.Server;

/// <summary>
/// Registered as a DI singleton (see <see cref="Program.Configure"/>) so it is reachable
/// by any handler or hosted service that is constructor-injected with it — including the
/// DiagnosticsPublisher added in a later task. The OmniSharp LSP handler pipeline does not
/// guarantee a given IJsonRpcHandler is resolved as a singleton, so the DocumentChanged
/// event is deliberately kept off XamlTextDocumentSyncHandler itself and lives here instead.
/// </summary>
public sealed class DocumentEvents
{
    public event Action<Document>? DocumentChanged;

    /// <summary>
    /// Raised when the client closes a document. Everything that
    /// already listened to <see cref="DocumentChanged"/> is untouched, and a subscriber that only
    /// cares about edits simply never subscribes here. Carries the URI rather than a
    /// <see cref="Document"/> because by the time this fires the document is already out of
    /// <see cref="DocumentStore"/> - the URI is all that is left, and all a subscriber needs to
    /// drop per-document state and clear what it published for it.
    /// </summary>
    public event Action<DocumentUri>? DocumentClosed;

    public void RaiseDocumentChanged(Document document) => DocumentChanged?.Invoke(document);

    public void RaiseDocumentClosed(DocumentUri uri) => DocumentClosed?.Invoke(uri);
}
