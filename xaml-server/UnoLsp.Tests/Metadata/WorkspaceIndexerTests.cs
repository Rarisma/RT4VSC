using UnoLsp.Metadata;
using static UnoLsp.Tests.Metadata.MiniprojectFixture;

namespace UnoLsp.Tests.Metadata;

public class WorkspaceIndexerTests
{
    [Fact]
    public async Task Indexer_builds_context_without_assets_json()
    {
        var indexer = new WorkspaceIndexer(new[] { FixtureRoot });
        await indexer.InitializeAsync();
        var ctx = indexer.ContextFor(Path.Combine(FixtureRoot, "MainPage.xaml"))!;
        Assert.Equal("Mini.App", ctx.RootNamespace);
        Assert.False(ctx.MetadataLoaded);                    // no restore has run — degraded, no crash
        var types = ctx.ResolveXmlNamespace("using:Mini.App.Controls").ToList();
        Assert.Contains(types, t => t.Name == "Badge");      // source types still resolve
    }

    // A workspace root can contain more than one project - a nested csproj marks the boundary
    // of a second, independent project. ContextFor must resolve a document under the nested
    // project's directory to the NESTED project (the longest directory-prefix match), and the
    // outer project's own source scan must not have swallowed the nested project's files (the
    // "files claimed by a nested csproj's directory belong to the nested project" rule).
    [Fact]
    public async Task ContextFor_resolves_nearest_csproj_for_a_nested_project_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Outer.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <RootNamespace>Outer</RootNamespace>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "OuterFile.cs"), """
            namespace Outer;
            public class OuterThing { public string Name { get; set; } = ""; }
            """);

        var nestedDir = Path.Combine(root, "Nested");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(nestedDir, "Inner.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <RootNamespace>Inner</RootNamespace>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(nestedDir, "InnerFile.cs"), """
            namespace Inner;
            public class InnerThing { public string Name { get; set; } = ""; }
            """);

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        var outerCtx = indexer.ContextFor(Path.Combine(root, "OuterFile.cs"))!;
        var innerCtx = indexer.ContextFor(Path.Combine(nestedDir, "InnerFile.cs"))!;

        Assert.Equal("Outer", outerCtx.RootNamespace);
        Assert.Equal("Inner", innerCtx.RootNamespace);
        Assert.NotSame(outerCtx, innerCtx);

        // The nested project's file must not have been claimed by the outer project's scan.
        Assert.Null(outerCtx.Sources.GetType("Inner.InnerThing"));
        Assert.NotNull(innerCtx.Sources.GetType("Inner.InnerThing"));
        Assert.NotNull(outerCtx.Sources.GetType("Outer.OuterThing"));
    }

    // Project-directory keys are separator-terminated, and that is what keeps a sibling
    // directory which merely shares a name PREFIX ("foobar") out of the project in "foo": a
    // bare string prefix match would hand /root/foobar/Other.xaml to /root/foo/Foo.csproj. This
    // boundary must hold under the case-insensitive comparison too (see the next test).
    [Fact]
    public async Task ContextFor_does_not_let_a_project_claim_a_sibling_sharing_its_name_prefix()
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var fooDir = Path.Combine(root, "foo");
        var foobarDir = Path.Combine(root, "foobar");
        Directory.CreateDirectory(fooDir);
        Directory.CreateDirectory(foobarDir);
        File.WriteAllText(Path.Combine(fooDir, "Foo.csproj"), MinimalCsproj("Foo"));
        File.WriteAllText(Path.Combine(fooDir, "FooPage.xaml"), "<Page />");
        File.WriteAllText(Path.Combine(foobarDir, "Other.xaml"), "<Page />");

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        Assert.Equal("Foo", indexer.ContextFor(Path.Combine(fooDir, "FooPage.xaml"))!.RootNamespace);
        Assert.Null(indexer.ContextFor(Path.Combine(foobarDir, "Other.xaml")));
        Assert.Null(indexer.ContextFor(Path.Combine(root, "FOOBAR", "Other.xaml"))); // nor under any casing
    }

    // macOS and Windows default to case-insensitive filesystems: a document path spelled in a
    // different case from the on-disk project directory (VS Code's lowercase drive letter on
    // Windows is the everyday instance) still belongs to that project. Linux is case-sensitive,
    // so there the differently-cased spelling is a different - and unknown - directory. One test,
    // both branches, so it is meaningful on every CI platform rather than skipped on one.
    [Fact]
    public async Task ContextFor_matches_the_project_directory_case_insensitively_on_windows_and_macos()
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var projectDir = Path.Combine(root, "MyProject");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "My.csproj"), MinimalCsproj("My"));
        File.WriteAllText(Path.Combine(projectDir, "MainPage.xaml"), "<Page />");

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        var differentlyCased = Path.Combine(root, "MYPROJECT", "MainPage.xaml");
        var ctx = indexer.ContextFor(differentlyCased);

        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            Assert.NotNull(ctx);
            Assert.Equal("My", ctx!.RootNamespace);
            Assert.Same(indexer.ContextFor(Path.Combine(projectDir, "MainPage.xaml")), ctx);
        }
        else
        {
            Assert.Null(ctx);
        }
    }

    // ---------------------------------------------------------------------------------------
    // <ProjectReference> resolution.
    // ---------------------------------------------------------------------------------------

    // The everyday real-world Uno layout: an App project plus a shared class library it
    // references. The App's context must know the Lib context (and not itself); the Lib's must
    // stay empty - a ProjectReference is a one-way edge, and the library cannot see its consumer.
    [Fact]
    public async Task Project_references_are_resolved_across_the_workspaces_projects()
    {
        var indexer = await MultiprojectFixture.IndexAsync();
        var app = indexer.ContextFor(MultiprojectFixture.AppMainPageXaml)!;
        var lib = indexer.ContextFor(MultiprojectFixture.LibGaugeSource)!;

        Assert.Equal("Multi.App", app.RootNamespace);
        Assert.Equal("Multi.Lib", lib.RootNamespace);

        Assert.Contains(lib, app.ReferencedProjects);
        Assert.DoesNotContain(app, app.ReferencedProjects);   // never itself
        Assert.Empty(lib.ReferencedProjects);                 // the edge is one-way
    }

    // A ProjectReference chain is transitive: what App can see is everything Lib can see too.
    // Closure order is breadth-first from the direct references, deduplicated.
    [Fact]
    public async Task Project_references_are_transitive_and_deduplicated()
    {
        var root = NewTempDir();
        WriteProject(root, "A", "A", "..\\B\\B.csproj", "..\\C\\C.csproj");
        WriteProject(root, "B", "B", "..\\C\\C.csproj");
        WriteProject(root, "C", "C");

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        var a = indexer.ContextFor(Path.Combine(root, "A", "A.csproj"))!;
        var b = indexer.ContextFor(Path.Combine(root, "B", "B.csproj"))!;
        var c = indexer.ContextFor(Path.Combine(root, "C", "C.csproj"))!;

        Assert.Equal(new[] { b, c }, a.ReferencedProjects);   // B then C, C listed once
        Assert.Equal(new[] { c }, b.ReferencedProjects);
        Assert.Empty(c.ReferencedProjects);
    }

    // Two projects referencing each other is illegal MSBuild, but a half-finished edit can
    // produce it and the closure walk must terminate rather than recurse forever. Each side sees
    // the other, neither sees itself.
    [Fact]
    public async Task A_reference_cycle_terminates_and_never_includes_the_project_itself()
    {
        var root = NewTempDir();
        WriteProject(root, "A", "A", "..\\B\\B.csproj");
        WriteProject(root, "B", "B", "..\\A\\A.csproj");

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        var a = indexer.ContextFor(Path.Combine(root, "A", "A.csproj"))!;
        var b = indexer.ContextFor(Path.Combine(root, "B", "B.csproj"))!;

        Assert.Equal(new[] { b }, a.ReferencedProjects);
        Assert.Equal(new[] { a }, b.ReferencedProjects);
    }

    // A reference to a project outside the workspace (or to one that simply isn't there) is
    // ignored, not an error - the workspace may legitimately be only part of a bigger solution.
    [Fact]
    public async Task An_unresolvable_project_reference_is_ignored()
    {
        var root = NewTempDir();
        WriteProject(root, "A", "A", "..\\..\\Elsewhere\\Missing.csproj", "..\\B\\B.csproj");

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        var a = indexer.ContextFor(Path.Combine(root, "A", "A.csproj"))!;
        Assert.Empty(a.ReferencedProjects);
    }

    // Windows-style backslash separators are what MSBuild writes; a hand-edited or Rider-written
    // csproj can carry forward slashes instead. Both have to resolve, on every platform.
    [Fact]
    public async Task Forward_slash_project_reference_paths_resolve_too()
    {
        var root = NewTempDir();
        WriteProject(root, "A", "A", "../B/B.csproj");
        WriteProject(root, "B", "B");

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        var a = indexer.ContextFor(Path.Combine(root, "A", "A.csproj"))!;
        var b = indexer.ContextFor(Path.Combine(root, "B", "B.csproj"))!;
        Assert.Equal(new[] { b }, a.ReferencedProjects);
    }

    // The referencing project's view must be LIVE, not a snapshot taken at initialize time: a
    // save inside the referenced library rescans that library's own SourceIndex, and the App -
    // which holds the same SourceIndex instance in its VisibleSources - has to see the change.
    [Fact]
    public async Task A_rescan_inside_a_referenced_project_is_visible_to_the_referencing_project()
    {
        var root = NewTempDir();
        WriteProject(root, "App", "App", "..\\Lib\\Lib.csproj");
        WriteProject(root, "Lib", "Lib");

        var gauge = Path.Combine(root, "Lib", "Gauge.cs");
        File.WriteAllText(gauge, """
            namespace Lib.Controls;
            public partial class Gauge : Control { public int Level { get; set; } }
            """);

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        var app = indexer.ContextFor(Path.Combine(root, "App", "App.csproj"))!;
        var before = app.ResolveXmlNamespace("using:Lib.Controls").Single(t => t.Name == "Gauge");
        Assert.DoesNotContain(before.Members, m => m.Name == "Ticks");

        File.WriteAllText(gauge, """
            namespace Lib.Controls;
            public partial class Gauge : Control { public int Level { get; set; } public int Ticks { get; set; } }
            """);
        indexer.OnFileChanged(gauge);

        var after = app.ResolveXmlNamespace("using:Lib.Controls").Single(t => t.Name == "Gauge");
        Assert.Contains(after.Members, m => m.Name == "Ticks");
    }

    // ---- A .csproj edit relinks the whole project graph -------------------
    //
    // No per-file rescan can absorb a project-file edit: the reference graph is computed across
    // every context at once, so adding a <ProjectReference> used to require restarting the editor.

    [Fact]
    public async Task Adding_a_project_reference_to_a_csproj_relinks_the_graph_without_a_restart()
    {
        var root = NewTempDir();
        WriteProject(root, "App", "App");            // no reference yet
        WriteProject(root, "Lib", "Lib");

        var appCsproj = Path.Combine(root, "App", "App.csproj");

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();
        Assert.Empty(indexer.ContextFor(appCsproj)!.ReferencedProjects);

        // The edit a developer makes when they add the library to the app.
        WriteProject(root, "App", "App", "..\\Lib\\Lib.csproj");
        indexer.OnFileChanged(appCsproj);
        await indexer.PendingReindex;

        var app = indexer.ContextFor(appCsproj)!;
        var lib = indexer.ContextFor(Path.Combine(root, "Lib", "Lib.csproj"))!;
        Assert.Equal(new[] { lib }, app.ReferencedProjects);
    }

    [Fact]
    public async Task A_csproj_that_appears_after_the_initial_scan_becomes_a_project_of_its_own()
    {
        var root = NewTempDir();
        WriteProject(root, "App", "App");

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        var lateCsproj = Path.Combine(root, "Late", "Late.csproj");
        Assert.Null(indexer.ContextFor(lateCsproj)); // nothing there yet, not even a directory

        WriteProject(root, "Late", "Late");
        indexer.OnFileChanged(lateCsproj);
        await indexer.PendingReindex;

        // A brand-new .csproj has no context to look up when the notification arrives, which is
        // exactly why the re-index is dispatched before OnFileChanged's ContextFor gate.
        Assert.Equal("Late", indexer.ContextFor(lateCsproj)!.RootNamespace);
    }

    // Overlapping rebuilds must not publish out of order. Two rebuilds can be
    // in flight at once (a .csproj change arriving during the initial scan, two quick saves) and
    // they finish in whatever order the thread pool decides - so the LAST ONE STARTED, which has
    // the freshest view of disk, is the only one allowed to publish.
    //
    // Deterministic in the direction that matters: with the generation guard, the newest build
    // always sees project B (written before it started) and is always the one that lands, so this
    // never flakes. Without the guard it fails whenever an older build happens to finish last -
    // likely here, but a race, which is why this is a guard rather than a strict mutation pin.
    [Fact]
    public async Task An_older_overlapping_re_index_never_publishes_over_a_newer_one()
    {
        for (int round = 0; round < 3; round++)
        {
            var root = NewTempDir();
            WriteProject(root, "A", "A");

            var indexer = new WorkspaceIndexer(new[] { root });
            await indexer.InitializeAsync();

            var inFlight = new List<Task>();
            for (int i = 0; i < 5; i++)
            {
                inFlight.Add(indexer.InitializeAsync()); // started BEFORE B exists
            }

            WriteProject(root, "B", "B", "..\\A\\A.csproj");
            inFlight.Add(indexer.InitializeAsync()); // the newest: the only one that may publish

            await Task.WhenAll(inFlight);

            var a = indexer.ContextFor(Path.Combine(root, "A", "A.csproj"));
            var b = indexer.ContextFor(Path.Combine(root, "B", "B.csproj"));
            Assert.NotNull(a);
            Assert.NotNull(b);
            Assert.Equal(new[] { a! }, b!.ReferencedProjects);

            Directory.Delete(root, recursive: true);
        }
    }

    private static string NewTempDir()
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        return root;
    }

    // One project directory under `root`, holding `name`.csproj with the given RootNamespace and
    // one <ProjectReference Include="..."/> per entry in `projectReferences` (written verbatim,
    // so a test can choose the separator style or an unresolvable path).
    private static void WriteProject(string root, string dirName, string rootNamespace, params string[] projectReferences)
    {
        var dir = Path.Combine(root, dirName);
        Directory.CreateDirectory(dir);

        var references = projectReferences.Length == 0
            ? string.Empty
            : "  <ItemGroup>\n" +
              string.Concat(projectReferences.Select(r => "    <ProjectReference Include=\"" + r + "\" />\n")) +
              "  </ItemGroup>\n";

        File.WriteAllText(
            Path.Combine(dir, dirName + ".csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup>\n" +
            "    <TargetFramework>net8.0</TargetFramework>\n" +
            "    <RootNamespace>" + rootNamespace + "</RootNamespace>\n" +
            "  </PropertyGroup>\n" +
            references +
            "</Project>\n");
    }

    private static string MinimalCsproj(string rootNamespace) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
        "  <PropertyGroup>\n" +
        "    <TargetFramework>net8.0</TargetFramework>\n" +
        "    <RootNamespace>" + rootNamespace + "</RootNamespace>\n" +
        "  </PropertyGroup>\n" +
        "</Project>\n";
}
