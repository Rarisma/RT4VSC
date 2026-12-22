using UnoLsp.Features.Navigation;
using UnoLsp.Metadata;
using UnoLsp.Parsing;
using UnoLsp.Tests.Metadata;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The three <see cref="DefinitionResolver.ResolveAt"/> rules and the
/// <see cref="DefinitionResolver.ReferencesAt"/> rule, exercised against
/// the miniproject fixture (source-only <c>Mini.App.Controls.Badge</c>, App.xaml's
/// AccentBrush/TitleSize resources, MainPage.xaml's x:Name "Title").
/// </summary>
public class DefinitionResolverTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Lazy<ProjectContext> LazyMiniproject = new(BuildMiniproject);

    // Built directly rather than through WorkspaceIndexer, exactly like CompletionEngineTests -
    // DefinitionResolver consumes only Sources/Xaml/CsprojPath/RootNamespace, and
    // WorkspaceIndexer's own discovery/scan behavior has its own test suite.
    private static ProjectContext BuildMiniproject() => new()
    {
        CsprojPath = Path.Combine(MiniprojectFixture.FixtureRoot, "Mini.csproj"),
        RootNamespace = "Mini.App",
        Sources = SourceIndex.Scan(MiniprojectFixture.FixtureFiles("*.cs")),
        Xaml = XamlIndex.Scan(MiniprojectFixture.FixtureFiles("*.xaml")),
    };

    private static string Doc(string body) =>
        "<Page x:Class=\"Mini.App.MainPage\"\n" +
        "      xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:controls=\"using:Mini.App.Controls\">\n" +
        body + "\n</Page>";

    private static int After(string text, string marker) =>
        text.IndexOf(marker, StringComparison.Ordinal) + marker.Length;

    private static NavTarget? Definition(string text, string marker) =>
        DefinitionResolver.ResolveAt(XamlDocument.Parse(text), After(text, marker), LazyMiniproject.Value);

    private static IReadOnlyList<NavTarget> References(string text, string marker) =>
        DefinitionResolver.ReferencesAt(XamlDocument.Parse(text), After(text, marker), LazyMiniproject.Value);

    private static string AppXamlPath => Path.Combine(MiniprojectFixture.FixtureRoot, "App.xaml");
    private static string MainPageXamlPath => Path.Combine(MiniprojectFixture.FixtureRoot, "MainPage.xaml");
    private static string MainPageCsPath => Path.Combine(MiniprojectFixture.FixtureRoot, "MainPage.xaml.cs");
    private static string BadgeCsPath => Path.Combine(MiniprojectFixture.FixtureRoot, "Controls", "Badge.cs");

    // ---- Rule 1: {StaticResource K}/{ThemeResource K} -> the x:Key declaration ----------------

    [Fact]
    public void StaticResource_usage_resolves_to_the_x_key_declaration_in_App_xaml()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource AccentBrush}\" />");

        var target = Definition(text, "{StaticResource Accent");

        Assert.NotNull(target);
        Assert.Equal(AppXamlPath, target!.FilePath);

        var expectedOffset = LazyMiniproject.Value.Xaml.Resources.Single(r => r.Key == "AccentBrush").Offset;
        Assert.Equal(expectedOffset, target.Offset);
    }

    [Fact]
    public void ThemeResource_usage_resolves_to_the_x_key_declaration()
    {
        var text = Doc("  <TextBlock Text=\"{ThemeResource TitleSize}\" />");

        var target = Definition(text, "{ThemeResource Title");

        Assert.NotNull(target);
        Assert.Equal(AppXamlPath, target!.FilePath);
    }

    [Fact]
    public void StaticResource_usage_of_an_unknown_key_resolves_to_nothing()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource Bogus}\" />");

        Assert.Null(Definition(text, "{StaticResource Bog"));
    }

    // ---- Rule 2: custom-control element name -> the class declaration -------------------------

    [Fact]
    public void Custom_control_element_local_name_resolves_to_its_class_declaration_in_Badge_cs()
    {
        var text = Doc("  <controls:Badge Label=\"new\" />");

        var target = Definition(text, "<controls:Ba");

        Assert.NotNull(target);
        Assert.Equal(BadgeCsPath, target!.FilePath);

        var expectedOffset = LazyMiniproject.Value.Sources.GetType("Mini.App.Controls.Badge")!.Offset;
        Assert.Equal(expectedOffset, target.Offset);
    }

    // Cursor anywhere on the element name - prefix OR local part - resolves the same way.
    [Fact]
    public void Custom_control_element_prefix_also_resolves_to_its_class_declaration()
    {
        var text = Doc("  <controls:Badge Label=\"new\" />");

        var target = Definition(text, "<contr");

        Assert.NotNull(target);
        Assert.Equal(BadgeCsPath, target!.FilePath);
    }

    [Fact]
    public void Framework_element_name_under_the_default_namespace_resolves_to_nothing()
    {
        var text = Doc("  <Grid />");

        // "Grid" is a WinUI type, not a source type - no source declaration to jump to, and the
        // default (bare presentation) xmlns names no explicit CLR namespace to search anyway.
        Assert.Null(Definition(text, "<Gr"));
    }

    // ---- Rule 3: {x:Bind path} -> the x:Class type's member(s) --------------------------------

    [Fact]
    public void XBind_first_segment_resolves_to_the_property_declaration_on_the_x_class_type()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Greeting}\" />");

        var target = Definition(text, "{x:Bind Gree");

        Assert.NotNull(target);
        Assert.Equal(MainPageCsPath, target!.FilePath);

        var expectedOffset = LazyMiniproject.Value.Sources.GetType("Mini.App.MainPage")!
            .Members.Single(m => m.Name == "Greeting").Offset;
        Assert.Equal(expectedOffset, target.Offset);
    }

    // A dotted deeper segment resolves like completion's chain, landing on the FINAL
    // segment's member when it resolves.
    [Fact]
    public void XBind_dotted_path_resolves_to_the_final_segments_member_when_resolvable()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Featured.Label}\" />");

        var target = Definition(text, "{x:Bind Featured.La");

        Assert.NotNull(target);
        Assert.Equal(BadgeCsPath, target!.FilePath);

        var expectedOffset = LazyMiniproject.Value.Sources.GetType("Mini.App.Controls.Badge")!
            .Members.Single(m => m.Name == "Label").Offset;
        Assert.Equal(expectedOffset, target.Offset);
    }

    // ... else the first segment's, when the final segment doesn't resolve.
    [Fact]
    public void XBind_dotted_path_falls_back_to_the_first_segment_when_the_final_segment_does_not_resolve()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Featured.Bogus}\" />");

        var target = Definition(text, "{x:Bind Featured.Bo");

        Assert.NotNull(target);
        Assert.Equal(MainPageCsPath, target!.FilePath);

        var expectedOffset = LazyMiniproject.Value.Sources.GetType("Mini.App.MainPage")!
            .Members.Single(m => m.Name == "Featured").Offset;
        Assert.Equal(expectedOffset, target.Offset);
    }

    [Fact]
    public void XBind_of_an_unresolvable_first_segment_resolves_to_nothing()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Bogus}\" />");

        Assert.Null(Definition(text, "{x:Bind Bog"));
    }

    // ---- ReferencesAt: resource keys -----------------------------------------------------------

    [Fact]
    public void References_on_AccentBrush_includes_the_declaration_and_the_MainPage_usage()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource AccentBrush}\" />");

        var results = References(text, "{StaticResource Accent");

        Assert.True(results.Count >= 2, $"expected >= 2 references, got {results.Count}");
        Assert.Contains(results, r => r.FilePath == AppXamlPath);
        Assert.Contains(results, r => r.FilePath == MainPageXamlPath);
    }

    // References also fires from the x:Key DECLARATION itself, not only from a usage.
    [Fact]
    public void References_from_the_x_key_declaration_include_declaration_and_every_usage()
    {
        var text =
            "<Application xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <Application.Resources>\n" +
            "    <SolidColorBrush x:Key=\"AccentBrush\" Color=\"Red\" />\n" +
            "  </Application.Resources>\n</Application>";

        var results = References(text, "x:Key=\"Accent");

        Assert.True(results.Count >= 2, $"expected >= 2 references, got {results.Count}");
        Assert.Contains(results, r => r.FilePath == AppXamlPath);
        Assert.Contains(results, r => r.FilePath == MainPageXamlPath);
    }

    [Fact]
    public void References_on_a_key_with_no_usages_still_includes_the_declaration()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource TitleSize}\" />");

        var results = References(text, "{StaticResource Title");

        Assert.Contains(results, r => r.FilePath == AppXamlPath);
    }

    // ---- ReferencesAt: element names (x:Name) --------------------------------------------------

    // x:Name references = declaration + ElementName=K members in Binding extensions +
    // Storyboard.TargetName=K attribute values, workspace-wide. The shared miniproject fixture has
    // no such usage (MainPage.xaml's only x:Name, "Title", is never referenced this way), so this
    // uses a small, self-contained temp project instead of mutating the shared fixture.
    //
    // Matching "a bare Target=K attribute value" would be wrong:
    // it false-positives on ANY attribute literally named "Target",
    // regardless of what it means. Only the one idiomatic
    // WinUI/Uno spelling that actually names an element by x:Name this way counts:
    // Storyboard.TargetName="K". Split into two tests: (a) the idiomatic attribute IS matched;
    // (b) an unrelated bare "Target" attribute is NOT.
    private static (string Dir, string PageXamlPath, ProjectContext Project) NewTempXamlProject(string body)
    {
        var dir = Path.Combine(Path.GetTempPath(), "unolsp-navtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        var pageXamlPath = Path.Combine(dir, "Page1.xaml");
        File.WriteAllText(pageXamlPath,
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <Grid>\n" + body + "\n  </Grid>\n</Page>");

        var project = new ProjectContext
        {
            CsprojPath = Path.Combine(dir, "Temp.csproj"),
            RootNamespace = "Temp",
            Sources = SourceIndex.Scan(Array.Empty<string>()),
            Xaml = XamlIndex.Scan(new[] { pageXamlPath }),
        };

        return (dir, pageXamlPath, project);
    }

    [Fact]
    public void References_on_an_x_name_value_include_declaration_ElementName_and_StoryboardTargetName_usages()
    {
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <TextBlock Text=\"{Binding ElementName=Title}\" />\n" +
            "    <DoubleAnimation Storyboard.TargetName=\"Title\" />");
        try
        {
            var docText = File.ReadAllText(pageXamlPath);
            int offset = docText.IndexOf("x:Name=\"Title", StringComparison.Ordinal) + "x:Name=\"Ti".Length;

            var results = DefinitionResolver.ReferencesAt(XamlDocument.Parse(docText), offset, project);

            // declaration + ElementName= usage + Storyboard.TargetName= usage.
            Assert.True(results.Count >= 3, $"expected >= 3 references, got {results.Count}");
            Assert.All(results, r => Assert.Equal(pageXamlPath, r.FilePath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void References_on_an_x_name_value_do_not_match_an_unrelated_bare_Target_attribute()
    {
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <SomeControl Target=\"Title\" />"); // a property that merely happens to be named "Target"
        try
        {
            var docText = File.ReadAllText(pageXamlPath);
            int offset = docText.IndexOf("x:Name=\"Title", StringComparison.Ordinal) + "x:Name=\"Ti".Length;

            var results = DefinitionResolver.ReferencesAt(XamlDocument.Parse(docText), offset, project);

            // Only the declaration itself - the bare "Target" attribute must not be treated as a
            // usage of the x:Name "Title".
            var target = Assert.Single(results);
            Assert.Equal(pageXamlPath, target.FilePath);

            var expectedOffset = project.Xaml.Names.Single(n => n.Name == "Title").Offset;
            Assert.Equal(expectedOffset, target.Offset);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Robustness ------------------------------------------------------------------------

    [Fact]
    public void ResolveAt_and_ReferencesAt_never_throw_on_malformed_input()
    {
        string[] garbage =
        {
            string.Empty, "<", "</", "<<<>>>", "<Page", "<Page ", "<Page a=", "<Page a=\"",
            "<!-- <Page", "<Page>{{{{", "\"\"\"", "<Page x:=\"\" />",
        };

        foreach (var text in garbage)
        {
            for (int offset = -1; offset <= text.Length + 1; offset++)
            {
                var doc = XamlDocument.Parse(text);
                _ = DefinitionResolver.ResolveAt(doc, offset, LazyMiniproject.Value);
                var refs = DefinitionResolver.ReferencesAt(doc, offset, LazyMiniproject.Value);
                Assert.NotNull(refs);
            }
        }
    }

    // ---- Consumer call sites switched onto ProjectContext's multi-project views ----
    //
    // Exercised against the App+Lib fixture (MultiprojectFixture) - App.csproj carries a
    // <ProjectReference> to Lib.csproj. Built through the real WorkspaceIndexer, not a hand-built
    // ProjectContext like BuildMiniproject above: ReferencedProjects is only ever populated by
    // WorkspaceIndexer.LinkProjectReferences, so a hand-built context has an empty closure and
    // would prove nothing about the widening under test (same rationale as
    // CompletionEngineTests' own multi-project region).

    private static string AppMainPageDoc(string body) =>
        "<Page x:Class=\"Multi.App.MainPage\"\n" +
        "      xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:lib=\"using:Multi.Lib.Controls\">\n" +
        body + "\n</Page>";

    private static string LibGaugeThemesXamlPath =>
        Path.Combine(MultiprojectFixture.LibDir, "Themes", "Generic.xaml");

    // Site #8 (ResolveElementDefinition): project.Sources.GetType -> a first-match search over
    // VisibleSources.
    [Fact]
    public async Task Go_to_definition_on_a_referenced_projects_control_element_lands_in_its_class_declaration()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text = AppMainPageDoc("  <lib:Gauge Level=\"3\" />");

        var target = DefinitionResolver.ResolveAt(XamlDocument.Parse(text), After(text, "<lib:Ga"), appProject);

        Assert.NotNull(target);
        Assert.Equal(MultiprojectFixture.LibGaugeSource, target!.FilePath);
    }

    // Site #7 (ResolveResourceKeyTarget): project.Xaml.Resources -> VisibleXaml.
    [Fact]
    public async Task Go_to_definition_on_a_referenced_projects_resource_key_lands_in_its_declaration()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text = AppMainPageDoc("  <TextBlock Text=\"{StaticResource LibBrush}\" />");

        var target = DefinitionResolver.ResolveAt(XamlDocument.Parse(text), After(text, "{StaticResource Lib"), appProject);

        Assert.NotNull(target);
        Assert.Equal(LibGaugeThemesXamlPath, target!.FilePath);
    }

    // Site #9 (ResolveBindTarget): project.Sources.GetType -> a first-match search over
    // VisibleSources - here the x:Class itself names a type that lives only in the referenced
    // project.
    [Fact]
    public async Task XBind_root_type_lookup_resolves_an_x_class_declared_in_a_referenced_project()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text =
            "<Page x:Class=\"Multi.Lib.Controls.Gauge\"\n" +
            "      xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <TextBlock Text=\"{x:Bind Level}\" />\n</Page>";

        var target = DefinitionResolver.ResolveAt(XamlDocument.Parse(text), After(text, "{x:Bind Lev"), appProject);

        Assert.NotNull(target);
        Assert.Equal(MultiprojectFixture.LibGaugeSource, target!.FilePath);
    }

    // ResourceKeyReferences plus the ProjectXamlFiles walk:
    // find-references on a Lib-declared resource key
    // must surface BOTH the Lib declaration (via VisibleXaml) and the App-side usage (via the
    // disk walk now also covering the App project's own directory with includeReferences: true -
    // which it always did; the widening here is that the SAME key's Lib declaration is now also
    // reachable from an App-triggered search). The App usage comes from the real, on-disk
    // App/MainPage.xaml fixture file (not the synthetic trigger `text` below, which only locates
    // the caret) - MultiprojectFixture's own doc comment confirms MainPage.xaml uses
    // {StaticResource LibBrush} verbatim.
    [Fact]
    public async Task References_on_a_referenced_projects_resource_key_include_the_declaration_and_the_referencing_projects_usage()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text = AppMainPageDoc("  <TextBlock Text=\"{StaticResource LibBrush}\" />");

        var results = DefinitionResolver.ReferencesAt(XamlDocument.Parse(text), After(text, "{StaticResource Lib"), appProject);

        Assert.True(results.Count >= 2, $"expected >= 2 references, got {results.Count}");
        Assert.Contains(results, r => r.FilePath == LibGaugeThemesXamlPath);
        Assert.Contains(results, r => r.FilePath == MultiprojectFixture.AppMainPageXaml);
    }

    // The test above proves the App-triggered search finds BOTH files, but the App-side match
    // there comes from App's own directory (always scanned, widened or not) and the Lib-side
    // match comes from VisibleXaml (an index read, not the disk walk) - so on its own it does not
    // pin the ProjectXamlFiles(includeReferences: true) widening itself (checked: reverting
    // that one flag to false left it green). This test isolates exactly that: a resource key
    // whose only USAGE lives inside a file in the referenced project's own directory, with no
    // usage anywhere in the referencing project - findable only by a disk walk that actually
    // crosses into Lib's directory. A self-contained temp two-project pair (mirroring
    // MultiprojectFixture's own App/Lib shape) rather than the shared read-only fixture, since
    // that shape isn't one fixtures/multiproject happens to have - same rationale as
    // NewTempXamlProject above for the x:Name tests.
    private static (string Root, string DeclarePath, string UsagePath) NewTempReferencePair()
    {
        var root = Path.Combine(Path.GetTempPath(), "unolsp-navtest-refs-" + Guid.NewGuid().ToString("N"));
        var appDir = Path.Combine(root, "App");
        var libDir = Path.Combine(root, "Lib");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(libDir);

        File.WriteAllText(Path.Combine(appDir, "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup>\n" +
            "    <TargetFramework>net8.0</TargetFramework>\n" +
            "    <RootNamespace>TempApp.App</RootNamespace>\n" +
            "  </PropertyGroup>\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"..\\Lib\\Lib.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>");

        File.WriteAllText(Path.Combine(libDir, "Lib.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup>\n" +
            "    <TargetFramework>net8.0</TargetFramework>\n" +
            "    <RootNamespace>TempApp.Lib</RootNamespace>\n" +
            "  </PropertyGroup>\n" +
            "</Project>");

        var declarePath = Path.Combine(libDir, "Declare.xaml");
        File.WriteAllText(declarePath,
            "<ResourceDictionary xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <SolidColorBrush x:Key=\"Shared\" Color=\"Blue\" />\n" +
            "</ResourceDictionary>");

        var usagePath = Path.Combine(libDir, "Usage.xaml");
        File.WriteAllText(usagePath,
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <Grid>\n    <TextBlock Foreground=\"{StaticResource Shared}\" />\n  </Grid>\n</Page>");

        return (root, declarePath, usagePath);
    }

    [Fact]
    public async Task References_triggered_from_the_referencing_project_find_a_usage_that_lives_only_inside_the_referenced_projects_own_directory()
    {
        var (root, declarePath, usagePath) = NewTempReferencePair();
        try
        {
            var indexer = new WorkspaceIndexer(new[] { root });
            await indexer.InitializeAsync();
            var appProject = indexer.ContextFor(Path.Combine(root, "App", "App.csproj"))!;

            Assert.NotEmpty(appProject.ReferencedProjects); // sanity: the link actually happened

            var text =
                "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
                "  <TextBlock Text=\"{StaticResource Shared}\" />\n</Page>";

            var results = DefinitionResolver.ReferencesAt(
                XamlDocument.Parse(text), After(text, "{StaticResource Sha"), appProject);

            Assert.Contains(results, r => r.FilePath == declarePath); // the x:Key declaration
            Assert.Contains(results, r => r.FilePath == usagePath);   // the Lib-internal usage
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- The file walk is deduplicated -----------------------------------
    //
    // ProjectXamlFiles used to concatenate "every .xaml under my own directory" with "every .xaml
    // under each referenced project's directory" and hand the result straight out. In the
    // everyday nested layout below - the class library living INSIDE the app project's folder -
    // those two walks are the same files, so every reference in them came back twice: duplicated
    // find-references results, and (since RenameResolver builds one edit per reference) two
    // overlapping edits for one occurrence, which is a corrupt WorkspaceEdit.
    private static (string Root, string AppCsproj, string DeclarePath, string UsagePath) NewNestedTempReferencePair()
    {
        var root = Path.Combine(Path.GetTempPath(), "unolsp-navtest-nested-" + Guid.NewGuid().ToString("N"));
        var appDir = Path.Combine(root, "App");
        var libDir = Path.Combine(appDir, "Lib"); // nested INSIDE the app project's own directory
        Directory.CreateDirectory(libDir);

        var appCsproj = Path.Combine(appDir, "App.csproj");
        File.WriteAllText(appCsproj,
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup>\n" +
            "    <TargetFramework>net8.0</TargetFramework>\n" +
            "    <RootNamespace>NestedApp</RootNamespace>\n" +
            "  </PropertyGroup>\n" +
            "  <ItemGroup>\n" +
            "    <ProjectReference Include=\"Lib\\Lib.csproj\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>");

        File.WriteAllText(Path.Combine(libDir, "Lib.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup>\n" +
            "    <TargetFramework>net8.0</TargetFramework>\n" +
            "    <RootNamespace>NestedLib</RootNamespace>\n" +
            "  </PropertyGroup>\n" +
            "</Project>");

        var declarePath = Path.Combine(libDir, "Declare.xaml");
        File.WriteAllText(declarePath,
            "<ResourceDictionary xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <SolidColorBrush x:Key=\"Shared\" Color=\"Blue\" />\n" +
            "</ResourceDictionary>");

        var usagePath = Path.Combine(libDir, "Usage.xaml");
        File.WriteAllText(usagePath,
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <Grid>\n    <TextBlock Foreground=\"{StaticResource Shared}\" />\n  </Grid>\n</Page>");

        return (root, appCsproj, declarePath, usagePath);
    }

    [Fact]
    public async Task References_are_not_duplicated_when_a_referenced_projects_directory_is_nested_inside_the_referencing_ones()
    {
        var (root, appCsproj, declarePath, usagePath) = NewNestedTempReferencePair();
        try
        {
            var indexer = new WorkspaceIndexer(new[] { root });
            await indexer.InitializeAsync();
            var appProject = indexer.ContextFor(appCsproj)!;

            Assert.NotEmpty(appProject.ReferencedProjects); // sanity: the link actually happened

            var text =
                "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
                "  <TextBlock Text=\"{StaticResource Shared}\" />\n</Page>";

            var results = DefinitionResolver.ReferencesAt(
                XamlDocument.Parse(text), After(text, "{StaticResource Sha"), appProject);

            Assert.Contains(results, r => r.FilePath == declarePath);
            Assert.Contains(results, r => r.FilePath == usagePath);
            Assert.Equal(
                results.Select(r => (r.FilePath, r.Offset)).Distinct().Count(),
                results.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- The RootNamespace-prefixed hops in ResolveBindType --------------
    //
    // DefinitionResolver.ResolveBindType mirrors CompletionEngine's own three-step lookup, and
    // its steps 2 and 3 were uncovered for the same reason (see the matching region in
    // CompletionEngineTests, and RootNamespaceHopFixture's doc comment).

    [Fact]
    public async Task XBind_definition_follows_a_member_typed_with_its_own_projects_bare_type_name()
    {
        using var fixture = await RootNamespaceHopFixture.CreateAsync();
        var text = RootNamespaceHopFixture.AppDoc("  <TextBlock Text=\"{x:Bind Own.Tag}\" />");

        var target = DefinitionResolver.ResolveAt(
            XamlDocument.Parse(text), After(text, "{x:Bind Own.T"), fixture.App);

        Assert.NotNull(target);
        Assert.Equal(fixture.GadgetSourcePath, target!.FilePath);

        var expected = fixture.App.Sources.GetType("HopApp.Gadget")!.Members.Single(m => m.Name == "Tag");
        Assert.Equal(expected.Offset, target.Offset);
    }

    [Fact]
    public async Task XBind_definition_follows_a_member_typed_with_a_referenced_projects_bare_type_name()
    {
        using var fixture = await RootNamespaceHopFixture.CreateAsync();
        var text = RootNamespaceHopFixture.AppDoc("  <TextBlock Text=\"{x:Bind Item.Caption}\" />");

        var target = DefinitionResolver.ResolveAt(
            XamlDocument.Parse(text), After(text, "{x:Bind Item.Cap"), fixture.App);

        // Lands in the LIBRARY's own source file, reached only through step 3 (the referenced
        // project's own RootNamespace against its own sources).
        Assert.NotNull(target);
        Assert.Equal(fixture.WidgetSourcePath, target!.FilePath);

        var lib = Assert.Single(fixture.App.ReferencedProjects);
        var expected = lib.Sources.GetType("HopLib.Widget")!.Members.Single(m => m.Name == "Caption");
        Assert.Equal(expected.Offset, target.Offset);
    }
}
