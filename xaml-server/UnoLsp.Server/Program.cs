using Microsoft.Extensions.DependencyInjection;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Server;
using UnoLsp.Metadata;

namespace UnoLsp.Server;

public static class Program
{
    public static async Task Main(string[] args)
    {
        var server = await LanguageServer.From(options => Configure(options,
            Console.OpenStandardInput(), Console.OpenStandardOutput()));
        await server.WaitForExit;
    }

    public static void Configure(LanguageServerOptions options, Stream input, Stream output)
    {
        options
            .WithInput(input)
            .WithOutput(output)
            .WithServices(s => s
                .AddSingleton<DocumentStore>()
                .AddSingleton<DocumentEvents>()
                .AddSingleton<DiagnosticsPublisher>()
                .AddSingleton<WorkspaceIndexerHost>())
            .WithHandler<XamlTextDocumentSyncHandler>()
            .WithHandler<DocumentSymbolHandler>()
            .WithHandler<CompletionHandler>()
            .WithHandler<HoverHandler>()
            .WithHandler<SemanticTokensHandler>()
            .WithHandler<DefinitionHandler>()
            .WithHandler<ReferencesHandler>()
            .WithHandler<WatchedFilesHandler>()
            .WithHandler<FormattingHandler>()
            .WithHandler<DocumentRangeFormattingHandler>()
            .WithHandler<CodeActionHandler>()
            .WithHandler<DocumentColorHandler>()
            .WithHandler<ColorPresentationHandler>()
            .WithHandler<RenameHandler>()
            .WithHandler<PrepareRenameHandler>()
            .OnInitialize((server, request, _) =>
            {
                // The client's workspace roots only exist here, in the initialize request - and
                // WorkspaceIndexer's constructor snapshots the roots it's given, so it cannot be
                // built any earlier. WorkspaceIndexerHost (see its own doc comment) is the
                // no-argument DI singleton that lets handlers be constructed before this point.
                server.GetRequiredService<WorkspaceIndexerHost>().Indexer =
                    new WorkspaceIndexer(WorkspaceRootsFrom(request));
                return Task.CompletedTask;
            })
            .OnInitialized((server, _, _, _) =>
            {
                // Deliberately NOT awaited: scanning a large workspace's .cs/.xaml files and
                // reading its restored assemblies takes seconds, and blocking here would stall the
                // whole session behind it. Requests arriving before the scan lands see a null
                // ProjectContext and degrade to XML-only answers, which is exactly the behavior
                // the "no restore yet" rung of the degradation ladder already specifies.
                var indexer = server.GetRequiredService<WorkspaceIndexerHost>().Indexer;
                if (indexer is not null)
                {
                    _ = IndexInBackgroundAsync(indexer, server);
                }

                return Task.CompletedTask;
            })
            .OnStarted((server, _) =>
            {
                // DiagnosticsPublisher isn't an IJsonRpcHandler (it handles no requests), so
                // nothing else would ever resolve it from the DI container, and a DI singleton
                // that's never resolved is simply never constructed. Force that resolution here,
                // once the server has started: ILanguageServer implements IServiceProvider over
                // the same container used to construct .WithHandler<T>() handlers, so
                // DiagnosticsPublisher's own constructor-injected ILanguageServerFacade resolves
                // to this same running server. This has to happen here rather than inline above
                // because Configure runs *before* that container (and the server it builds)
                // exists - OnStarted is the first point at which both are available.
                server.GetRequiredService<DiagnosticsPublisher>();
                return Task.CompletedTask;
            });
    }

    private static async Task IndexInBackgroundAsync(WorkspaceIndexer indexer, ILanguageServerFacade server)
    {
        try
        {
            await indexer.InitializeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // WorkspaceIndexer already degrades rather than throwing for every failure it
            // anticipates; this is the last line of defense so an unanticipated one can't become
            // an unobserved faulted task on a fire-and-forget path. Logged, because a workspace
            // that silently never finishes indexing looks identical to one that has no project.
            ServerLog.Error(server, "workspace indexing", ex);
        }
    }

    /// <summary>
    /// The workspace roots to index, preferring the multi-root <c>workspaceFolders</c> the modern
    /// protocol sends and falling back through the deprecated single-root <c>rootUri</c>/
    /// <c>rootPath</c> fields for older clients. An empty result (a client that opened a single
    /// loose file with no folder) leaves the indexer with nothing to scan, which is correct: there
    /// is no project, so every document degrades to XML-only completion.
    /// </summary>
    private static IEnumerable<string> WorkspaceRootsFrom(InitializeParams request)
    {
        var roots = new List<string>();

        if (request.WorkspaceFolders is { } folders)
        {
            foreach (var folder in folders)
            {
                Add(folder.Uri.GetFileSystemPath());
            }
        }

        if (roots.Count == 0 && request.RootUri is not null)
        {
            Add(request.RootUri.GetFileSystemPath());
        }

#pragma warning disable CS0618 // RootPath is deprecated in the protocol, but old clients still send only it.
        if (roots.Count == 0)
        {
            Add(request.RootPath);
        }
#pragma warning restore CS0618

        return roots;

        void Add(string? path)
        {
            if (!string.IsNullOrEmpty(path) && !roots.Contains(path, StringComparer.Ordinal))
            {
                roots.Add(path);
            }
        }
    }
}
