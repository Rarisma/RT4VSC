using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Workspace;

namespace UnoLsp.Server;

/// <summary>
/// <c>workspace/didChangeWatchedFiles</c> - the wiring that keeps the workspace index honest
/// after the initial scan. Without it, <c>WorkspaceIndexer.OnFileChanged</c>
/// would never be called by anything: a class renamed in
/// C#, a resource added to another XAML file, or - the one that matters most - a first NuGet
/// restore completing would leave every later answer stale until the editor was restarted.
///
/// Four globs - one per index the workspace owns, plus the project files that define the
/// workspace's shape:
/// <list type="bullet">
/// <item><c>**/*.cs</c> -&gt; that file's contributions to <c>SourceIndex</c> are rescanned;</item>
/// <item><c>**/*.xaml</c> and <c>**/*.axaml</c> -&gt; the same for <c>XamlIndex</c> (resource keys, x:Class);</item>
/// <item><c>**/obj/project.assets.json</c> -&gt; a restore finished, so that project's whole
/// assembly <c>MetadataCatalog</c> is reloaded;</item>
/// <item><c>**/*.csproj</c> -&gt; the project graph itself changed, so the
/// whole workspace is re-indexed and its <c>&lt;ProjectReference&gt;</c> edges relinked - see
/// <see cref="WorkspaceIndexer.OnFileChanged"/>. Without this glob, adding a project reference
/// required restarting the editor before the library's types resolved.</item>
/// </list>
///
/// The assets.json case gets one extra step. It is the moment a project climbs a rung of the
/// degradation ladder - from "no metadata, XML-only answers" to "fully resolved" - and every
/// already-open XAML document is, at that instant, showing diagnostics computed without any
/// metadata at all. Nothing else would ever recompute them: diagnostics are published on document
/// CHANGE, and a restore changes no document. So each open document is re-announced through
/// <see cref="DocumentEvents"/>, which puts it back through
/// <see cref="DiagnosticsPublisher"/>'s normal debounced path - the same code, the same 300 ms
/// coalescing, no second publishing route to keep in sync.
///
/// Every body is wrapped in try/catch, like every other handler here: a malformed notification
/// (or a URI that isn't a filesystem path at all) must not take the server down.
/// </summary>
public sealed class WatchedFilesHandler : DidChangeWatchedFilesHandlerBase
{
    private const string AssetsFileName = "project.assets.json";
    private const string ObjDirectoryName = "obj";

    /// <summary>The globs this handler asks the client to watch, one per index the workspace owns.
    /// Public so the registration itself is assertable without an LSP harness - a silently empty
    /// or mistyped watcher list is the exact failure mode that would make every rule below
    /// untestably dead.</summary>
    public static readonly IReadOnlyList<string> WatchedGlobs =
        new[] { "**/*.cs", "**/*.xaml", "**/*.axaml", "**/obj/project.assets.json", "**/*.csproj" };

    private readonly WorkspaceIndexerHost _workspace;
    private readonly DocumentStore _store;
    private readonly DocumentEvents _events;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public WatchedFilesHandler(
        WorkspaceIndexerHost workspace,
        DocumentStore store,
        DocumentEvents events,
        ILanguageServerFacade? server = null)
    {
        _workspace = workspace;
        _store = store;
        _events = events;
        _server = server;
    }

    public override Task<Unit> Handle(DidChangeWatchedFilesParams request, CancellationToken cancellationToken)
    {
        try
        {
            // Null until the initialize handshake has run (see WorkspaceIndexerHost): a watched-file
            // notification that early has nothing to update, and the pending full scan will pick the
            // change up anyway.
            var indexer = _workspace.Indexer;
            bool assetsChanged = false;

            foreach (var change in request.Changes ?? Enumerable.Empty<FileEvent>())
            {
                string? path = change?.Uri?.GetFileSystemPath();
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                indexer?.OnFileChanged(path);

                if (IsRestoreOutput(path))
                {
                    assetsChanged = true;
                }
            }

            if (assetsChanged)
            {
                RepublishOpenDocuments();
            }
        }
        catch (Exception ex)
        {
            // Swallow (but log): a bad watched-files notification must not take the server down.
            ServerLog.Error(_server, "workspace/didChangeWatchedFiles", ex);
        }

        return Unit.Task;
    }

    /// <summary>
    /// Whether a path is a NuGet restore's own output - <c>obj/project.assets.json</c> - and not
    /// merely something whose name happens to end that way. A suffix test alone matches
    /// <c>my-project.assets.json</c>, which is an ordinary file with no restore semantics at all;
    /// treating one as a completed restore would republish every open document's diagnostics for
    /// no reason. Both halves are checked: the file name exactly, and its parent directory.
    /// </summary>
    private static bool IsRestoreOutput(string path)
    {
        if (!string.Equals(Path.GetFileName(path), AssetsFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parent = Path.GetFileName(Path.GetDirectoryName(path));
        return string.Equals(parent, ObjDirectoryName, StringComparison.OrdinalIgnoreCase);
    }

    private void RepublishOpenDocuments()
    {
        foreach (var document in _store.All())
        {
            try
            {
                _events.RaiseDocumentChanged(document);
            }
            catch (Exception ex)
            {
                // One document failing to re-announce must not stop the rest.
                ServerLog.Error(_server, "republishing " + document.Uri, ex);
            }
        }
    }

    protected override DidChangeWatchedFilesRegistrationOptions CreateRegistrationOptions(
        DidChangeWatchedFilesCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            Watchers = new Container<OmniSharp.Extensions.LanguageServer.Protocol.Models.FileSystemWatcher>(
                WatchedGlobs.Select(Watch)),
        };

    private static OmniSharp.Extensions.LanguageServer.Protocol.Models.FileSystemWatcher Watch(string glob) =>
        new()
        {
            // The explicit constructor rather than the string implicit conversion: the latter is
            // annotated as possibly returning null, which the compiler rightly flags.
            GlobPattern = new GlobPattern(glob),
            Kind = WatchKind.Create | WatchKind.Change | WatchKind.Delete,
        };
}
