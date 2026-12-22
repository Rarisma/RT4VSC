using UnoLsp.Metadata;

namespace UnoLsp.Server;

/// <summary>
/// The DI singleton that owns the workspace's <see cref="WorkspaceIndexer"/>.
///
/// Why a holder instead of registering <see cref="WorkspaceIndexer"/> itself: the indexer's
/// constructor snapshots its workspace roots (<c>workspaceRoots.ToList()</c>), and those roots
/// only exist once the client's <c>initialize</c> request arrives - but OmniSharp constructs
/// every <c>.WithHandler&lt;T&gt;()</c> handler, and with it every singleton those handlers
/// inject, during <c>LanguageServer.Create</c>, which runs BEFORE the initialize handshake
/// (checked against OmniSharp.Extensions.LanguageServer 0.19.9). A
/// <c>services.AddSingleton(_ =&gt; new WorkspaceIndexer(roots))</c> factory closing over a list
/// filled in <c>OnInitialize</c> would therefore capture an empty list and index nothing. This
/// holder is constructible with no arguments, so handler construction order stops mattering;
/// <see cref="Program.Configure"/> fills <see cref="Indexer"/> in its <c>OnInitialize</c> hook.
///
/// <see cref="Indexer"/> is written once from the initialize hook and read from LSP request
/// handlers on other threads, so it goes through <see cref="Volatile"/> for the same
/// acquire/release reasons <see cref="ProjectContext.Assemblies"/> does.
/// </summary>
public sealed class WorkspaceIndexerHost
{
    private WorkspaceIndexer? _indexer;

    public WorkspaceIndexer? Indexer
    {
        get => Volatile.Read(ref _indexer);
        set => Volatile.Write(ref _indexer, value);
    }

    /// <summary>
    /// The project context enclosing <paramref name="documentPath"/> (a filesystem path), or null
    /// when the workspace hasn't been indexed yet or no known .csproj encloses the document.
    /// Callers degrade to XML-only behavior on null - they never wait for indexing to finish.
    /// </summary>
    public ProjectContext? ContextFor(string? documentPath) =>
        string.IsNullOrEmpty(documentPath) ? null : Indexer?.ContextFor(documentPath);
}
