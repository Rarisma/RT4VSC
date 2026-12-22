using UnoLsp.Features.Navigation;
using UnoLsp.Metadata;
using UnoLsp.Parsing;
using UnoLsp.Tests.Metadata;

namespace UnoLsp.Tests.Features;

/// <summary>
/// <see cref="RenameResolver.Prepare"/> and <see cref="RenameResolver.Rename"/>, exercised
/// against the same miniproject fixture <see cref="DefinitionResolverTests"/> uses
/// (App.xaml's AccentBrush/TitleSize resources, MainPage.xaml's usage of AccentBrush and its
/// x:Name "Title") plus small self-contained temp projects for the ElementName cases the shared
/// fixture doesn't exercise (mirrors <c>DefinitionResolverTests.NewTempXamlProject</c>).
/// </summary>
public class RenameResolverTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Lazy<ProjectContext> LazyMiniproject = new(BuildMiniproject);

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

    private static string AppXamlPath => Path.Combine(MiniprojectFixture.FixtureRoot, "App.xaml");
    private static string MainPageXamlPath => Path.Combine(MiniprojectFixture.FixtureRoot, "MainPage.xaml");

    /// <summary>Applies every edit targeting <paramref name="filePath"/> to <paramref name="text"/>,
    /// right-to-left by span start so earlier offsets stay valid as later ones are applied.</summary>
    private static string ApplyAll(string text, IEnumerable<FileEdit> edits, string filePath)
    {
        foreach (var edit in edits.Where(e => e.FilePath == filePath).OrderByDescending(e => e.Span.Start))
        {
            text = text[..edit.Span.Start] + edit.NewText + text[edit.Span.End..];
        }

        return text;
    }

    private static (string Dir, string PageXamlPath, ProjectContext Project) NewTempXamlProject(string body)
    {
        var dir = Path.Combine(Path.GetTempPath(), "unolsp-renametest-" + Guid.NewGuid().ToString("N"));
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

    // ---- Prepare: resource keys -----------------------------------------------------------------

    [Fact]
    public void Prepare_on_a_StaticResource_usage_resolves_to_the_ResourceKey_kind()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource AccentBrush}\" />");

        var target = RenameResolver.Prepare(XamlDocument.Parse(text), After(text, "{StaticResource Accent"), LazyMiniproject.Value);

        Assert.NotNull(target);
        Assert.Equal("AccentBrush", target!.OldName);
        Assert.Equal(RenameKind.ResourceKey, target.Kind);
        Assert.Equal("AccentBrush", text.Substring(target.Span.Start, target.Span.Length));
    }

    [Fact]
    public void Prepare_on_a_ThemeResource_usage_resolves_to_the_ResourceKey_kind()
    {
        var text = Doc("  <TextBlock Text=\"{ThemeResource TitleSize}\" />");

        var target = RenameResolver.Prepare(XamlDocument.Parse(text), After(text, "{ThemeResource Title"), LazyMiniproject.Value);

        Assert.NotNull(target);
        Assert.Equal("TitleSize", target!.OldName);
        Assert.Equal(RenameKind.ResourceKey, target.Kind);
    }

    [Fact]
    public void Prepare_on_an_x_Key_value_resolves_to_the_ResourceKey_kind()
    {
        var text =
            "<Application xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <Application.Resources>\n" +
            "    <SolidColorBrush x:Key=\"AccentBrush\" Color=\"Red\" />\n" +
            "  </Application.Resources>\n</Application>";

        var target = RenameResolver.Prepare(XamlDocument.Parse(text), After(text, "x:Key=\"Accent"), LazyMiniproject.Value);

        Assert.NotNull(target);
        Assert.Equal("AccentBrush", target!.OldName);
        Assert.Equal(RenameKind.ResourceKey, target.Kind);
        Assert.Equal("AccentBrush", text.Substring(target.Span.Start, target.Span.Length));
    }

    // ---- Prepare: element names ------------------------------------------------------------------

    [Fact]
    public void Prepare_on_an_x_Name_value_resolves_to_the_ElementName_kind()
    {
        var text = Doc("  <TextBlock x:Name=\"Title\" />");

        var target = RenameResolver.Prepare(XamlDocument.Parse(text), After(text, "x:Name=\"Ti"), LazyMiniproject.Value);

        Assert.NotNull(target);
        Assert.Equal("Title", target!.OldName);
        Assert.Equal(RenameKind.ElementName, target.Kind);
        Assert.Equal("Title", text.Substring(target.Span.Start, target.Span.Length));
    }

    [Fact]
    public void Prepare_on_an_ElementName_usage_resolves_to_the_ElementName_kind()
    {
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <TextBlock Text=\"{Binding ElementName=Title}\" />");
        try
        {
            var text = File.ReadAllText(pageXamlPath);
            int offset = After(text, "ElementName=Ti");

            var target = RenameResolver.Prepare(XamlDocument.Parse(text), offset, project);

            Assert.NotNull(target);
            Assert.Equal("Title", target!.OldName);
            Assert.Equal(RenameKind.ElementName, target.Kind);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Prepare_on_a_StoryboardTargetName_usage_resolves_to_the_ElementName_kind()
    {
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <DoubleAnimation Storyboard.TargetName=\"Title\" />");
        try
        {
            var text = File.ReadAllText(pageXamlPath);
            int offset = After(text, "Storyboard.TargetName=\"Ti");

            var target = RenameResolver.Prepare(XamlDocument.Parse(text), offset, project);

            Assert.NotNull(target);
            Assert.Equal("Title", target!.OldName);
            Assert.Equal(RenameKind.ElementName, target.Kind);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Prepare: nothing there -------------------------------------------------------------------

    [Fact]
    public void Prepare_on_an_element_tag_name_resolves_to_nothing()
    {
        var text = Doc("  <TextBlock Text=\"hi\" />");

        Assert.Null(RenameResolver.Prepare(XamlDocument.Parse(text), After(text, "<TextBl"), LazyMiniproject.Value));
    }

    [Fact]
    public void Prepare_on_plain_element_text_resolves_to_nothing()
    {
        var text = Doc("  <TextBlock>hello world</TextBlock>");

        Assert.Null(RenameResolver.Prepare(XamlDocument.Parse(text), After(text, "hello wor"), LazyMiniproject.Value));
    }

    [Fact]
    public void Prepare_on_an_unrelated_attribute_value_resolves_to_nothing()
    {
        var text = Doc("  <TextBlock Text=\"hi\" />");

        Assert.Null(RenameResolver.Prepare(XamlDocument.Parse(text), After(text, "Text=\"h"), LazyMiniproject.Value));
    }

    // ---- Rename: resource key, both files (apply-and-check) ---------------------------------------

    [Fact]
    public void Rename_of_AccentBrush_to_MainBrush_updates_the_declaration_and_the_usage()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource AccentBrush}\" />");
        int offset = After(text, "{StaticResource Accent");

        var edits = RenameResolver.Rename(XamlDocument.Parse(text), offset, "MainBrush", LazyMiniproject.Value);

        Assert.True(edits.Count >= 2, $"expected >= 2 edits, got {edits.Count}");
        Assert.All(edits, e => Assert.Equal("MainBrush", e.NewText));
        Assert.Contains(edits, e => e.FilePath == AppXamlPath);
        Assert.Contains(edits, e => e.FilePath == MainPageXamlPath);

        // Exact-span check: every edit's span covers exactly the old name text, nothing more.
        foreach (var edit in edits)
        {
            string original = File.ReadAllText(edit.FilePath);
            Assert.Equal("AccentBrush", original.Substring(edit.Span.Start, edit.Span.Length));
        }

        // Apply-and-check: the result equals the original text with "AccentBrush" replaced,
        // computed independently via String.Replace rather than re-deriving it from the same
        // logic under test.
        string originalApp = File.ReadAllText(AppXamlPath);
        string originalMainPage = File.ReadAllText(MainPageXamlPath);

        string appliedApp = ApplyAll(originalApp, edits, AppXamlPath);
        string appliedMainPage = ApplyAll(originalMainPage, edits, MainPageXamlPath);

        Assert.Equal(originalApp.Replace("AccentBrush", "MainBrush"), appliedApp);
        Assert.Equal(originalMainPage.Replace("AccentBrush", "MainBrush"), appliedMainPage);
    }

    [Fact]
    public void Rename_triggered_from_the_x_Key_declaration_also_updates_the_usage()
    {
        var text =
            "<Application xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <Application.Resources>\n" +
            "    <SolidColorBrush x:Key=\"AccentBrush\" Color=\"Red\" />\n" +
            "  </Application.Resources>\n</Application>";

        var edits = RenameResolver.Rename(XamlDocument.Parse(text), After(text, "x:Key=\"Accent"), "MainBrush", LazyMiniproject.Value);

        Assert.True(edits.Count >= 2, $"expected >= 2 edits, got {edits.Count}");
        Assert.Contains(edits, e => e.FilePath == AppXamlPath);
        Assert.Contains(edits, e => e.FilePath == MainPageXamlPath);
    }

    [Fact]
    public void Rename_of_a_key_with_no_usages_still_renames_the_declaration()
    {
        var text = Doc("  <TextBlock Text=\"{ThemeResource TitleSize}\" />");
        int offset = After(text, "{ThemeResource Title");

        var edits = RenameResolver.Rename(XamlDocument.Parse(text), offset, "HeaderSize", LazyMiniproject.Value);

        Assert.Contains(edits, e => e.FilePath == AppXamlPath && e.NewText == "HeaderSize");
    }

    // ---- Rename: multiple x:Key declarations sharing one key (light/dark dictionaries) -----------

    [Fact]
    public void Rename_of_a_resource_key_updates_every_declaration_when_more_than_one_shares_it()
    {
        var dir = Path.Combine(Path.GetTempPath(), "unolsp-renametest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var lightPath = Path.Combine(dir, "Light.xaml");
            var darkPath = Path.Combine(dir, "Dark.xaml");
            var usagePath = Path.Combine(dir, "Usage.xaml");

            File.WriteAllText(lightPath,
                "<ResourceDictionary xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
                "  <SolidColorBrush x:Key=\"AccentBrush\" Color=\"Red\" />\n</ResourceDictionary>");
            File.WriteAllText(darkPath,
                "<ResourceDictionary xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
                "  <SolidColorBrush x:Key=\"AccentBrush\" Color=\"Blue\" />\n</ResourceDictionary>");
            File.WriteAllText(usagePath,
                "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
                "  <TextBlock Text=\"{StaticResource AccentBrush}\" />\n</Page>");

            var project = new ProjectContext
            {
                CsprojPath = Path.Combine(dir, "Temp.csproj"),
                RootNamespace = "Temp",
                Sources = SourceIndex.Scan(Array.Empty<string>()),
                Xaml = XamlIndex.Scan(new[] { lightPath, darkPath, usagePath }),
            };

            var docText = File.ReadAllText(usagePath);
            int offset = After(docText, "{StaticResource Accent");

            var edits = RenameResolver.Rename(XamlDocument.Parse(docText), offset, "MainBrush", project);

            Assert.Equal(3, edits.Count); // 2 declarations + 1 usage
            Assert.Contains(edits, e => e.FilePath == lightPath);
            Assert.Contains(edits, e => e.FilePath == darkPath);
            Assert.Contains(edits, e => e.FilePath == usagePath);

            Assert.Equal(
                File.ReadAllText(lightPath).Replace("AccentBrush", "MainBrush"),
                ApplyAll(File.ReadAllText(lightPath), edits, lightPath));
            Assert.Equal(
                File.ReadAllText(darkPath).Replace("AccentBrush", "MainBrush"),
                ApplyAll(File.ReadAllText(darkPath), edits, darkPath));
            Assert.Equal(
                File.ReadAllText(usagePath).Replace("AccentBrush", "MainBrush"),
                ApplyAll(File.ReadAllText(usagePath), edits, usagePath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Rename: element names (declaration-triggered and usage-triggered) ------------------------

    [Fact]
    public void Rename_of_an_x_Name_updates_the_declaration_ElementName_and_StoryboardTargetName_usages()
    {
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <TextBlock Text=\"{Binding ElementName=Title}\" />\n" +
            "    <DoubleAnimation Storyboard.TargetName=\"Title\" />");
        try
        {
            var docText = File.ReadAllText(pageXamlPath);
            int offset = After(docText, "x:Name=\"Ti");

            var edits = RenameResolver.Rename(XamlDocument.Parse(docText), offset, "Header", project);

            Assert.True(edits.Count >= 3, $"expected >= 3 edits, got {edits.Count}");
            Assert.All(edits, e => Assert.Equal(pageXamlPath, e.FilePath));
            Assert.All(edits, e => Assert.Equal("Header", e.NewText));

            string applied = ApplyAll(docText, edits, pageXamlPath);
            Assert.DoesNotContain("Title", applied);
            Assert.Contains("x:Name=\"Header\"", applied);
            Assert.Contains("ElementName=Header", applied);
            Assert.Contains("Storyboard.TargetName=\"Header\"", applied);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Rename_triggered_from_an_ElementName_usage_still_updates_every_occurrence()
    {
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <TextBlock Text=\"{Binding ElementName=Title}\" />\n" +
            "    <DoubleAnimation Storyboard.TargetName=\"Title\" />");
        try
        {
            var docText = File.ReadAllText(pageXamlPath);
            int offset = After(docText, "ElementName=Ti");

            var edits = RenameResolver.Rename(XamlDocument.Parse(docText), offset, "Header", project);

            Assert.True(edits.Count >= 3, $"expected >= 3 edits, got {edits.Count}");
            string applied = ApplyAll(docText, edits, pageXamlPath);
            Assert.Contains("x:Name=\"Header\"", applied);
            Assert.Contains("ElementName=Header", applied);
            Assert.Contains("Storyboard.TargetName=\"Header\"", applied);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Rename_triggered_from_a_StoryboardTargetName_usage_still_updates_every_occurrence()
    {
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <TextBlock Text=\"{Binding ElementName=Title}\" />\n" +
            "    <DoubleAnimation Storyboard.TargetName=\"Title\" />");
        try
        {
            var docText = File.ReadAllText(pageXamlPath);
            int offset = After(docText, "Storyboard.TargetName=\"Ti");

            var edits = RenameResolver.Rename(XamlDocument.Parse(docText), offset, "Header", project);

            Assert.True(edits.Count >= 3, $"expected >= 3 edits, got {edits.Count}");
            string applied = ApplyAll(docText, edits, pageXamlPath);
            Assert.Contains("x:Name=\"Header\"", applied);
            Assert.Contains("ElementName=Header", applied);
            Assert.Contains("Storyboard.TargetName=\"Header\"", applied);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Rename_of_an_x_Name_does_not_touch_an_unrelated_bare_Target_attribute()
    {
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <SomeControl Target=\"Title\" />"); // a property that merely happens to be named "Target"
        try
        {
            var docText = File.ReadAllText(pageXamlPath);
            int offset = After(docText, "x:Name=\"Ti");

            var edits = RenameResolver.Rename(XamlDocument.Parse(docText), offset, "Header", project);

            var edit = Assert.Single(edits);
            Assert.Equal(pageXamlPath, edit.FilePath);

            string applied = ApplyAll(docText, edits, pageXamlPath);
            Assert.Contains("Target=\"Title\"", applied); // untouched
            Assert.Contains("x:Name=\"Header\"", applied);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Rename: x:Bind is never touched -----------------------------------------------------------

    [Fact]
    public void Rename_of_an_x_Name_does_not_touch_an_x_Bind_expression_sharing_the_same_text()
    {
        // "Title" here is a C# member reference via x:Bind, not an ElementName= usage - must be
        // left alone even though its text happens to match the element name being renamed.
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <TextBlock Text=\"{x:Bind Title}\" />");
        try
        {
            var docText = File.ReadAllText(pageXamlPath);
            int offset = After(docText, "x:Name=\"Ti");

            var edits = RenameResolver.Rename(XamlDocument.Parse(docText), offset, "Header", project);

            var edit = Assert.Single(edits);
            Assert.Equal(pageXamlPath, edit.FilePath);

            string applied = ApplyAll(docText, edits, pageXamlPath);
            Assert.Contains("{x:Bind Title}", applied); // untouched
            Assert.Contains("x:Name=\"Header\"", applied);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- IsValidName / newName validation -----------------------------------------------------------

    [Theory]
    [InlineData("AccentBrush", true)]
    [InlineData("Accent.Brush", true)]
    [InlineData("_private", true)]
    [InlineData("Ab1_2.C3", true)]
    [InlineData("", false)]
    [InlineData("1Bad", false)]
    [InlineData("Bad Name", false)]
    [InlineData("Bad-Name", false)]
    [InlineData(".Bad", false)]
    public void IsValidName_matches_the_documented_key_pattern(string name, bool expected)
    {
        Assert.Equal(expected, RenameResolver.IsValidName(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1BadStart")]
    [InlineData("Bad Name")]
    [InlineData("Bad-Name")]
    public void Rename_with_an_invalid_new_name_yields_no_edits(string newName)
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource AccentBrush}\" />");
        int offset = After(text, "{StaticResource Accent");

        var edits = RenameResolver.Rename(XamlDocument.Parse(text), offset, newName, LazyMiniproject.Value);

        Assert.Empty(edits);
    }

    [Fact]
    public void Rename_of_a_resource_key_to_a_dotted_new_name_is_allowed()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource AccentBrush}\" />");
        int offset = After(text, "{StaticResource Accent");

        var edits = RenameResolver.Rename(XamlDocument.Parse(text), offset, "Theme.Accent", LazyMiniproject.Value);

        Assert.NotEmpty(edits);
        Assert.All(edits, e => Assert.Equal("Theme.Accent", e.NewText));
    }

    [Fact]
    public void Rename_of_an_x_Name_to_a_dotted_new_name_is_rejected()
    {
        var (dir, pageXamlPath, project) = NewTempXamlProject("    <TextBlock x:Name=\"Title\" Text=\"hi\" />");
        try
        {
            var docText = File.ReadAllText(pageXamlPath);
            int offset = After(docText, "x:Name=\"Ti");

            var edits = RenameResolver.Rename(XamlDocument.Parse(docText), offset, "Foo.Bar", project);

            Assert.Empty(edits);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Robustness -----------------------------------------------------------------------------

    [Fact]
    public void Prepare_and_Rename_return_empty_for_null_inputs()
    {
        Assert.Null(RenameResolver.Prepare(null!, 0, LazyMiniproject.Value));
        Assert.Empty(RenameResolver.Rename(null!, 0, "NewName", LazyMiniproject.Value));
        Assert.Empty(RenameResolver.Rename(XamlDocument.Parse("<Page/>"), 0, "NewName", null!));
    }

    [Fact]
    public void Prepare_and_Rename_never_throw_on_malformed_input()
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
                _ = RenameResolver.Prepare(doc, offset, LazyMiniproject.Value);
                var edits = RenameResolver.Rename(doc, offset, "NewName", LazyMiniproject.Value);
                Assert.NotNull(edits);
            }
        }
    }

    // ---- Every offset comes from the caller's own text ---------------------
    //
    // The bug: RenameResolver.Rename derived (and validated) every occurrence's offset from
    // DISK, while RenameHandler measured the LSP Ranges for those offsets in the editor's
    // BUFFER. A file with an unsaved edit ABOVE the target - one prepended line is enough -
    // shifted the buffer relative to disk, so the Range named characters the offset never meant,
    // and applying the "rename" replaced unrelated text. The fix is a single text source: one
    // Func<string, string?> threaded through the workspace scan, the declaration re-location and
    // the old-name verification, and used again by the handler to measure the ranges.
    //
    // A line long enough that a mis-measured span cannot coincidentally still read "AccentBrush".
    private const string UnsavedPrefix = "<!-- an unsaved comment line, not on disk -->\n";

    /// <summary>A provider that reports exactly one file as dirty (with <paramref name="text"/>
    /// as its unsaved buffer) and every other file as not open - i.e. read it from disk. Exactly
    /// the shape <c>RenameHandler.TextProviderFor</c> builds over a real DocumentStore.</summary>
    private static Func<string, string?> DirtyProvider(string filePath, string text) =>
        path => string.Equals(path, filePath, StringComparison.Ordinal) ? text : null;

    [Fact]
    public void Rename_measures_a_dirty_usage_files_offsets_in_the_providers_text_not_on_disk()
    {
        string appText = File.ReadAllText(AppXamlPath);
        string dirtyMainPage = UnsavedPrefix + File.ReadAllText(MainPageXamlPath);
        int caret = After(appText, "x:Key=\"Accent");

        var clean = RenameResolver.Rename(
            XamlDocument.Parse(appText), caret, "MainBrush", LazyMiniproject.Value);
        var dirty = RenameResolver.Rename(
            XamlDocument.Parse(appText), caret, "MainBrush", LazyMiniproject.Value,
            DirtyProvider(MainPageXamlPath, dirtyMainPage));

        var cleanUsage = Assert.Single(clean, e => e.FilePath == MainPageXamlPath);
        var dirtyUsage = Assert.Single(dirty, e => e.FilePath == MainPageXamlPath);

        // Shifted by exactly the unsaved prepend, and still covering the old key text itself.
        Assert.Equal(cleanUsage.Span.Start + UnsavedPrefix.Length, dirtyUsage.Span.Start);
        Assert.Equal("AccentBrush", dirtyMainPage.Substring(dirtyUsage.Span.Start, dirtyUsage.Span.Length));

        // The other file is not dirty, so its own edits must not move.
        Assert.Equal(
            clean.Where(e => e.FilePath == AppXamlPath).Select(e => e.Span.Start),
            dirty.Where(e => e.FilePath == AppXamlPath).Select(e => e.Span.Start));
    }

    [Fact]
    public void Rename_finds_the_declaration_in_the_providers_text_when_the_declaration_file_is_dirty()
    {
        string mainPageText = File.ReadAllText(MainPageXamlPath);
        string dirtyApp = UnsavedPrefix + File.ReadAllText(AppXamlPath);
        int caret = After(mainPageText, "{StaticResource Accent");

        var clean = RenameResolver.Rename(
            XamlDocument.Parse(mainPageText), caret, "MainBrush", LazyMiniproject.Value);
        var dirty = RenameResolver.Rename(
            XamlDocument.Parse(mainPageText), caret, "MainBrush", LazyMiniproject.Value,
            DirtyProvider(AppXamlPath, dirtyApp));

        var cleanDeclaration = Assert.Single(clean, e => e.FilePath == AppXamlPath);
        var dirtyDeclaration = Assert.Single(dirty, e => e.FilePath == AppXamlPath);

        // The declaration is re-found in the provider's text - NOT read out of XamlIndex, whose
        // offsets were computed from disk and are exactly UnsavedPrefix.Length too small here.
        Assert.Equal(cleanDeclaration.Span.Start + UnsavedPrefix.Length, dirtyDeclaration.Span.Start);
        Assert.Equal("AccentBrush", dirtyApp.Substring(dirtyDeclaration.Span.Start, dirtyDeclaration.Span.Length));
    }

    [Fact]
    public void Rename_from_an_ElementName_usage_relocates_the_x_Name_declaration_in_the_providers_text()
    {
        // The usage-triggered fallback path (ResolveWorkspaceTargets re-locates the declaration
        // itself before scanning), with the declaration's own file dirty.
        var (dir, pageXamlPath, project) = NewTempXamlProject(
            "    <TextBlock x:Name=\"Title\" Text=\"hi\" />\n" +
            "    <TextBlock Text=\"{Binding ElementName=Title}\" />");
        try
        {
            string dirtyText = UnsavedPrefix + File.ReadAllText(pageXamlPath);
            int caret = After(dirtyText, "ElementName=Ti");

            var edits = RenameResolver.Rename(
                XamlDocument.Parse(dirtyText), caret, "Header", project,
                DirtyProvider(pageXamlPath, dirtyText));

            Assert.Equal(2, edits.Count); // the x:Name declaration + the ElementName= usage
            Assert.All(edits, e => Assert.Equal("Title", dirtyText.Substring(e.Span.Start, e.Span.Length)));
            Assert.Equal(
                dirtyText.Replace("Title", "Header"),
                ApplyAll(dirtyText, edits, pageXamlPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- A rename never crosses a nested project's boundary ----------------
    //
    // Both scenarios below guard against regressions. ProjectXamlFiles used to WALK the
    // filesystem, and that walk did not stop at a nested .csproj the way WorkspaceIndexer's own
    // file enumeration does - so "this project's .xaml files" silently swallowed a nested
    // project's files. Read-only find-references could shrug that off; rename writes edits at
    // whatever the scan turns up, so it rewrote identifiers belonging to a different project.
    // ProjectXamlFiles now takes the indexer's own per-project file set (XamlIndex.Files).

    /// <summary>A csproj with an optional single ProjectReference.</summary>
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

    private static string PageWith(string body) =>
        "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
        "  <Grid>\n" + body + "\n  </Grid>\n</Page>";

    [Fact]
    public async Task Renaming_an_x_Name_never_touches_a_nested_referenced_projects_same_named_element()
    {
        // App/ contains Lib/, and App references Lib. An x:Name is namescope-local, so Lib's own
        // "Title" is a different element that must not be renamed - and Lib's files are not App's
        // files even though they sit underneath App's directory.
        var root = Path.Combine(Path.GetTempPath(), "unolsp-renametest-nested-" + Guid.NewGuid().ToString("N"));
        var appDir = Path.Combine(root, "App");
        var libDir = Path.Combine(appDir, "Lib");
        Directory.CreateDirectory(libDir);
        try
        {
            File.WriteAllText(Path.Combine(appDir, "App.csproj"), Csproj("NestApp", "Lib\\Lib.csproj"));
            File.WriteAllText(Path.Combine(libDir, "Lib.csproj"), Csproj("NestLib"));

            var appPage = Path.Combine(appDir, "MainPage.xaml");
            var libPage = Path.Combine(libDir, "SomePage.xaml");
            File.WriteAllText(appPage, PageWith("    <TextBlock x:Name=\"Title\" Text=\"app\" />"));
            File.WriteAllText(libPage, PageWith("    <TextBlock x:Name=\"Title\" Text=\"lib\" />"));

            var indexer = new WorkspaceIndexer(new[] { root });
            await indexer.InitializeAsync();
            var appProject = indexer.ContextFor(Path.Combine(appDir, "App.csproj"))!;
            Assert.NotEmpty(appProject.ReferencedProjects); // sanity: the reference really is linked

            var docText = File.ReadAllText(appPage);
            var edits = RenameResolver.Rename(
                XamlDocument.Parse(docText), After(docText, "x:Name=\"Ti"), "Header", appProject);

            var edit = Assert.Single(edits);
            Assert.Equal(appPage, edit.FilePath);
            Assert.DoesNotContain(edits, e => e.FilePath == libPage);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Renaming_a_resource_key_never_touches_a_nested_unreferenced_projects_same_named_key()
    {
        // App/ contains Unrelated/, and App does NOT reference it - it is not in the closure at
        // all, so nothing about it is in scope for this rename.
        var root = Path.Combine(Path.GetTempPath(), "unolsp-renametest-nested-" + Guid.NewGuid().ToString("N"));
        var appDir = Path.Combine(root, "App");
        var unrelatedDir = Path.Combine(appDir, "Unrelated");
        Directory.CreateDirectory(unrelatedDir);
        try
        {
            File.WriteAllText(Path.Combine(appDir, "App.csproj"), Csproj("NestApp"));
            File.WriteAllText(Path.Combine(unrelatedDir, "Unrelated.csproj"), Csproj("NestOther"));

            var appXaml = Path.Combine(appDir, "App.xaml");
            var otherXaml = Path.Combine(unrelatedDir, "Styles.xaml");
            var dictionary =
                "<ResourceDictionary xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
                "  <SolidColorBrush x:Key=\"Shared\" Color=\"Red\" />\n</ResourceDictionary>";
            File.WriteAllText(appXaml, dictionary);
            File.WriteAllText(otherXaml, dictionary);

            var indexer = new WorkspaceIndexer(new[] { root });
            await indexer.InitializeAsync();
            var appProject = indexer.ContextFor(Path.Combine(appDir, "App.csproj"))!;

            var docText = File.ReadAllText(appXaml);
            var edits = RenameResolver.Rename(
                XamlDocument.Parse(docText), After(docText, "x:Key=\"Sha"), "MainBrush", appProject);

            var edit = Assert.Single(edits);
            Assert.Equal(appXaml, edit.FilePath);
            Assert.DoesNotContain(edits, e => e.FilePath == otherXaml);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
