using System.Collections.Concurrent;
using OmniSharp.Extensions.LanguageServer.Protocol;

namespace UnoLsp.Server;

public sealed record Document(DocumentUri Uri, string Text, int Version);

public sealed class DocumentStore
{
    private readonly ConcurrentDictionary<DocumentUri, Document> _docs = new();
    public void Open(DocumentUri uri, string text, int version) => _docs[uri] = new Document(uri, text, version);
    public void Update(DocumentUri uri, string text, int version) => _docs[uri] = new Document(uri, text, version);
    public void Close(DocumentUri uri) => _docs.TryRemove(uri, out _);
    public Document? Get(DocumentUri uri) => _docs.TryGetValue(uri, out var d) ? d : null;
    public IEnumerable<Document> All() => _docs.Values;
}
