using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using UnoLsp.Metadata;
using UnoLsp.Server;

namespace UnoLsp.Tests.Server;

/// <summary>
/// The file-watcher wiring: <c>workspace/didChangeWatchedFiles</c> -&gt;
/// <see cref="WorkspaceIndexer.OnFileChanged"/>, plus the diagnostics refresh that has to follow a
/// restore. Constructed directly rather than through the LSP container - all three dependencies
/// are plain classes, so the handler is testable without an LSP harness (the codebase has none).
/// </summary>
public class WatchedFilesHandlerTests
{
    private static DidChangeWatchedFilesParams Changed(params string[] paths) =>
        new()
        {
            Changes = new Container<FileEvent>(paths.Select(p => new FileEvent
            {
                Uri = DocumentUri.FromFileSystemPath(p),
                Type = FileChangeType.Changed,
            })),
        };

    private static string NewProjectDirectory(string csFileContent)
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Watched.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <RootNamespace>Watched</RootNamespace>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "Thing.cs"), csFileContent);
        return root;
    }

    [Fact]
    public void The_workspace_globs_are_registered()
    {
        // **/*.csproj is watched because a project-file edit changes the reference graph,
        // which no per-file rescan owns. **/*.axaml is Avalonia's markup extension.
        Assert.Equal(
            new[] { "**/*.cs", "**/*.xaml", "**/*.axaml", "**/obj/project.assets.json", "**/*.csproj" },
            WatchedFilesHandler.WatchedGlobs);
    }

    // Without this call, WorkspaceIndexer.OnFileChanged is dead
    // code and every index goes stale the moment the initial scan finishes.
    [Fact]
    public async Task A_changed_cs_file_is_rescanned_into_the_source_index()
    {
        var root = NewProjectDirectory("""
            namespace Watched;
            public class Thing { public string A { get; set; } = ""; }
            """);
        var csFile = Path.Combine(root, "Thing.cs");

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();
        var host = new WorkspaceIndexerHost { Indexer = indexer };

        var before = indexer.ContextFor(csFile)!.Sources.GetType("Watched.Thing")!;
        Assert.Contains(before.Members, m => m.Name == "A");
        Assert.DoesNotContain(before.Members, m => m.Name == "B");

        File.WriteAllText(csFile, """
            namespace Watched;
            public class Thing { public string A { get; set; } = ""; public int B { get; set; } }
            """);

        await Handler(host).Handle(Changed(csFile), CancellationToken.None);

        var after = indexer.ContextFor(csFile)!.Sources.GetType("Watched.Thing")!;
        Assert.Contains(after.Members, m => m.Name == "B");
    }

    // A restore is the one change that moves a project UP the degradation ladder without touching
    // any document, so nothing else would ever recompute the diagnostics already on screen.
    [Fact]
    public async Task An_assets_json_change_re_announces_every_open_document()
    {
        var events = new DocumentEvents();
        var store = new DocumentStore();
        var uri = DocumentUri.FromFileSystemPath(Path.Combine(Path.GetTempPath(), "Open.xaml"));
        store.Open(uri, "<Page />", 1);

        var announced = new List<DocumentUri>();
        events.DocumentChanged += d => announced.Add(d.Uri);

        var handler = new WatchedFilesHandler(new WorkspaceIndexerHost(), store, events);

        await handler.Handle(
            Changed(Path.Combine(Path.GetTempPath(), "proj", "obj", "project.assets.json")),
            CancellationToken.None);

        Assert.Equal(new[] { uri }, announced);
    }

    // A suffix test alone would call this a completed restore. It is an ordinary file.
    [Fact]
    public async Task A_file_merely_named_like_the_restore_output_does_not_re_announce()
    {
        var events = new DocumentEvents();
        var store = new DocumentStore();
        store.Open(DocumentUri.FromFileSystemPath(Path.Combine(Path.GetTempPath(), "Open.xaml")), "<Page />", 1);

        var announced = 0;
        events.DocumentChanged += _ => announced++;

        var handler = new WatchedFilesHandler(new WorkspaceIndexerHost(), store, events);

        // Right name, wrong directory; and right directory, wrong name.
        await handler.Handle(
            Changed(
                Path.Combine(Path.GetTempPath(), "proj", "my-project.assets.json"),
                Path.Combine(Path.GetTempPath(), "proj", "notobj", "project.assets.json"),
                Path.Combine(Path.GetTempPath(), "proj", "obj", "my-project.assets.json")),
            CancellationToken.None);

        Assert.Equal(0, announced);
    }

    [Fact]
    public async Task An_ordinary_source_change_does_not_re_announce_open_documents()
    {
        var events = new DocumentEvents();
        var store = new DocumentStore();
        store.Open(DocumentUri.FromFileSystemPath(Path.Combine(Path.GetTempPath(), "Open.xaml")), "<Page />", 1);

        var announced = 0;
        events.DocumentChanged += _ => announced++;

        var handler = new WatchedFilesHandler(new WorkspaceIndexerHost(), store, events);

        await handler.Handle(Changed(Path.Combine(Path.GetTempPath(), "Thing.cs")), CancellationToken.None);

        Assert.Equal(0, announced);
    }

    // Watched-file notifications can arrive before the initialize handshake has built the indexer,
    // and clients do send URIs that are not filesystem paths.
    [Fact]
    public async Task A_notification_before_indexing_or_with_an_unusable_uri_never_throws()
    {
        var handler = Handler(new WorkspaceIndexerHost());

        await handler.Handle(Changed(Path.Combine(Path.GetTempPath(), "Nothing.cs")), CancellationToken.None);
        await handler.Handle(new DidChangeWatchedFilesParams(), CancellationToken.None);
        await handler.Handle(
            new DidChangeWatchedFilesParams { Changes = new Container<FileEvent>() },
            CancellationToken.None);
    }

    // A .xaml save reaches the index through the sync handler too, not only through the watcher
    // glob: clients do not all report watched-file events for a document they already have open.
    // OnFileChanged is idempotent, so the two routes overlapping just rescans the same file twice.
    [Fact]
    public async Task Saving_a_xaml_document_rescans_it_into_the_xaml_index()
    {
        var root = NewProjectDirectory("namespace Watched; public class Thing { }");
        var xamlFile = Path.Combine(root, "App.xaml");
        File.WriteAllText(xamlFile, """
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <SolidColorBrush x:Key="Before" />
            </ResourceDictionary>
            """);

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();
        var host = new WorkspaceIndexerHost { Indexer = indexer };

        Assert.Contains(indexer.ContextFor(xamlFile)!.Xaml.Resources, r => r.Key == "Before");

        File.WriteAllText(xamlFile, """
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <SolidColorBrush x:Key="After" />
            </ResourceDictionary>
            """);

        var sync = new XamlTextDocumentSyncHandler(new DocumentStore(), new DocumentEvents(), host);
        await sync.Handle(
            new DidSaveTextDocumentParams
            {
                TextDocument = new TextDocumentIdentifier(DocumentUri.FromFileSystemPath(xamlFile)),
            },
            CancellationToken.None);

        Assert.Contains(indexer.ContextFor(xamlFile)!.Xaml.Resources, r => r.Key == "After");
    }

    // The notification for a .csproj has to reach the indexer's
    // full re-index, not just the per-file rescans the other three globs feed.
    [Fact]
    public async Task A_changed_csproj_relinks_the_project_reference_graph()
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var appDir = Path.Combine(root, "App");
        var libDir = Path.Combine(root, "Lib");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(libDir);

        var appCsproj = Path.Combine(appDir, "App.csproj");
        File.WriteAllText(appCsproj, Csproj("App"));
        File.WriteAllText(Path.Combine(libDir, "Lib.csproj"), Csproj("Lib"));

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();
        var host = new WorkspaceIndexerHost { Indexer = indexer };

        Assert.Empty(indexer.ContextFor(appCsproj)!.ReferencedProjects);

        File.WriteAllText(appCsproj, Csproj("App", "..\\Lib\\Lib.csproj"));
        await Handler(host).Handle(Changed(appCsproj), CancellationToken.None);
        await indexer.PendingReindex;

        var lib = indexer.ContextFor(Path.Combine(libDir, "Lib.csproj"))!;
        Assert.Equal(new[] { lib }, indexer.ContextFor(appCsproj)!.ReferencedProjects);
    }

    private static string Csproj(string rootNamespace, string? projectReference = null) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
        "  <PropertyGroup>\n" +
        "    <TargetFramework>net8.0</TargetFramework>\n" +
        "    <RootNamespace>" + rootNamespace + "</RootNamespace>\n" +
        "  </PropertyGroup>\n" +
        (projectReference is null
            ? string.Empty
            : "  <ItemGroup>\n    <ProjectReference Include=\"" + projectReference + "\" />\n  </ItemGroup>\n") +
        "</Project>\n";

    private static WatchedFilesHandler Handler(WorkspaceIndexerHost host) =>
        new(host, new DocumentStore(), new DocumentEvents());
}
