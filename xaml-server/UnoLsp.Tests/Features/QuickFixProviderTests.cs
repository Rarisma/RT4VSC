using UnoLsp.Features.CodeActions;
using UnoLsp.Features.Diagnostics;
using UnoLsp.Metadata;
using UnoLsp.Parsing;
using UnoLsp.Server;
using UnoLsp.Tests.Metadata;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The quick fixes offered for the diagnostics this server publishes.
///
/// The governing assertion in most tests here is not "the edit looks like this" but APPLY IT AND
/// RE-ANALYZE: the changes are applied to the source text and the resulting document is run back
/// through <see cref="DiagnosticsPublisher.Analyze"/>, which must no longer report the code the
/// fix claimed to fix. A fix that produces plausible-looking text that doesn't actually silence
/// the squiggle is worse than no fix at all, and only a round trip through the real analyzers can
/// tell the two apart.
///
/// The project context is built exactly as <see cref="MetadataAnalyzerTests"/> builds its own -
/// the miniproject fixture's source/XAML indexes - but with a catalog compiled here rather
/// than <see cref="TestCatalogs.WinUi"/>: the suggestion-ranking tests need an enum whose members
/// are deliberately near-misses of one another (<c>Left</c>/<c>Lef</c>/<c>Leftt</c>), which the
/// shared fixture has no reason to carry.
/// </summary>
public class QuickFixProviderTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string MarkupCompat = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    /// <summary>
    /// A WinUI-shaped surface with one deliberate addition over <see cref="TestCatalogs.WinUi"/>:
    /// <c>Dock</c>'s members are mutual near-misses, so "closest member first, then Levenshtein,
    /// capped at three" has something to actually order.
    /// </summary>
    private const string CatalogSource = """
        namespace Microsoft.UI.Xaml
        {
            public class DependencyObject { }
            public class UIElement : DependencyObject { public bool IsHitTestVisible { get; set; } }
            public class FrameworkElement : UIElement { public double Width { get; set; } }
            public enum Visibility { Visible, Collapsed }
        }
        namespace Microsoft.UI.Xaml.Controls
        {
            public class Control : Microsoft.UI.Xaml.FrameworkElement { }
            public class Page : Control { }
            public enum Dock { Left, Lef, Leftt, Lft, Center }
            public class TextBlock : Microsoft.UI.Xaml.FrameworkElement
            {
                public string Text { get; set; } = "";
                public Microsoft.UI.Xaml.Visibility Visibility { get; set; }
                public Dock Dock { get; set; }
            }
            public class Grid : Microsoft.UI.Xaml.FrameworkElement
            {
                public static int GetRow(Microsoft.UI.Xaml.UIElement e) => 0;
                public static void SetRow(Microsoft.UI.Xaml.UIElement e, int v) { }
            }
        }
        """;

    private static readonly Lazy<ProjectContext> LazyProject = new(() => new ProjectContext
    {
        CsprojPath = Path.Combine(MiniprojectFixture.FixtureRoot, "Mini.csproj"),
        RootNamespace = "Mini.App",
        Assemblies = TestCatalogs.CatalogFrom(CatalogSource, "Synthetic.QuickFix"),
        Sources = SourceIndex.Scan(MiniprojectFixture.FixtureFiles("*.cs")),
        Xaml = XamlIndex.Scan(MiniprojectFixture.FixtureFiles("*.xaml")),
    });

    private static ProjectContext Project => LazyProject.Value;

    // ---- harness ------------------------------------------------------------------------------

    private static IReadOnlyList<QuickFix> FixesFor(string text, ProjectContext? project = null) =>
        QuickFixProvider.GetFixes(XamlDocument.Parse(text), project ?? Project, WholeDocument(text));

    private static Span WholeDocument(string text) => new(0, text.Length);

    /// <summary>Applies a fix's changes to <paramref name="text"/>. The changes are disjoint, so
    /// applying them back-to-front keeps every span in the coordinate space it was computed in.</summary>
    private static string Apply(string text, QuickFix fix)
    {
        var result = text;
        foreach (var change in fix.Changes.OrderByDescending(c => c.Span.Start))
        {
            result = result.Remove(change.Span.Start, change.Span.Length).Insert(change.Span.Start, change.NewText);
        }

        return result;
    }

    private static IReadOnlyList<XamlDiagnostic> Analyze(string text, ProjectContext? project = null) =>
        DiagnosticsPublisher.Analyze(XamlDocument.Parse(text), project ?? Project);

    /// <summary>The strongest assertion this suite makes: applying <paramref name="fix"/> to
    /// <paramref name="text"/> leaves a document the analyzers no longer complain about with
    /// <paramref name="code"/>.</summary>
    private static string AssertFixSilences(string text, QuickFix fix, string code, ProjectContext? project = null)
    {
        Assert.Contains(Analyze(text, project), d => d.Code == code);
        var fixedText = Apply(text, fix);
        Assert.DoesNotContain(Analyze(fixedText, project), d => d.Code == code);
        return fixedText;
    }

    private static QuickFix Single(string text, string code, ProjectContext? project = null) =>
        Assert.Single(FixesFor(text, project), f => f.DiagnosticCode == code);

    // ---- fix 1: UNO0201, "add the prefix to mc:Ignorable" --------------------------------------

    [Fact]
    public void UNO0201_appends_the_prefix_to_an_existing_mc_Ignorable()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\"\n" +
            "      xmlns:android=\"http://uno.ui/android\"\n" +
            "      mc:Ignorable=\"d\">\n</Page>";

        var fix = Single(source, "UNO0201");

        Assert.Equal("Add 'android' to mc:Ignorable", fix.Title);
        Assert.True(fix.IsPreferred);
        var fixedText = AssertFixSilences(source, fix, "UNO0201");
        Assert.Contains("mc:Ignorable=\"d android\"", fixedText);
    }

    [Fact]
    public void UNO0201_adds_an_mc_Ignorable_attribute_when_the_root_declares_mc_but_has_none()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:wasm=\"http://uno.ui/wasm\">\n</Page>";

        var fix = Single(source, "UNO0201");

        Assert.Equal("Add 'wasm' to mc:Ignorable", fix.Title);
        var fixedText = AssertFixSilences(source, fix, "UNO0201");
        Assert.Contains("xmlns:wasm=\"http://uno.ui/wasm\" mc:Ignorable=\"wasm\"", fixedText);
    }

    [Fact]
    public void UNO0201_adds_both_the_mc_declaration_and_mc_Ignorable_when_the_root_has_neither()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:ios=\"http://uno.ui/ios\">\n</Page>";

        var fix = Single(source, "UNO0201");

        var fixedText = AssertFixSilences(source, fix, "UNO0201");
        Assert.Contains("xmlns:mc=\"" + MarkupCompat + "\" mc:Ignorable=\"ios\"", fixedText);
    }

    [Fact]
    public void UNO0201_picks_a_free_prefix_when_mc_is_already_bound_to_something_else()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:mc=\"http://mycompany.com/schemas\"\n" +
            "      xmlns:skia=\"http://uno.ui/skia\">\n</Page>";

        var fix = Single(source, "UNO0201");

        var fixedText = AssertFixSilences(source, fix, "UNO0201");
        Assert.DoesNotContain(Analyze(fixedText), d => d.Code == "UNO0002"); // no duplicate xmlns:mc
    }

    [Fact]
    public void UNO0201_is_offered_once_per_offending_prefix()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:android=\"http://uno.ui/android\"\n" +
            "      xmlns:ios=\"http://uno.ui/ios\">\n</Page>";

        var titles = FixesFor(source).Where(f => f.DiagnosticCode == "UNO0201").Select(f => f.Title).ToArray();

        Assert.Equal(new[] { "Add 'android' to mc:Ignorable", "Add 'ios' to mc:Ignorable" }, titles);
    }

    // ---- fix 2: UNO0202, "remove the prefix from mc:Ignorable" ---------------------------------

    [Fact]
    public void UNO0202_removes_just_the_offending_token_when_others_remain()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:android=\"http://uno.ui/android\"\n" +
            "      xmlns:win=\"" + Presentation + "\"\n" +
            "      mc:Ignorable=\"android win\">\n</Page>";

        var fix = Single(source, "UNO0202");

        Assert.Equal("Remove 'win' from mc:Ignorable", fix.Title);
        var fixedText = AssertFixSilences(source, fix, "UNO0202");
        Assert.Contains("mc:Ignorable=\"android\"", fixedText);
    }

    [Fact]
    public void UNO0202_removes_the_whole_attribute_and_its_leading_space_when_the_list_empties()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:win=\"" + Presentation + "\" mc:Ignorable=\"win\">\n</Page>";

        var fix = Single(source, "UNO0202");

        var fixedText = AssertFixSilences(source, fix, "UNO0202");
        Assert.DoesNotContain("Ignorable", fixedText);
        Assert.Contains("xmlns:win=\"" + Presentation + "\">", fixedText);
    }

    // ---- fix 3: UNO0203, "bind the prefix to the presentation namespace" -----------------------

    [Fact]
    public void UNO0203_rebinds_the_prefix_to_the_presentation_namespace()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:win=\"http://uno.ui/win\">\n</Page>";

        var fix = Single(source, "UNO0203");

        Assert.Equal("Bind 'win' to the presentation namespace", fix.Title);
        var fixedText = AssertFixSilences(source, fix, "UNO0203");
        Assert.Contains("xmlns:win=\"" + Presentation + "\"", fixedText);
    }

    // ---- fix 4: UNO0002, "remove the duplicate attribute" -------------------------------------

    [Fact]
    public void UNO0002_removes_the_second_occurrence_with_its_leading_whitespace()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <TextBlock Text=\"a\" Text=\"b\" />\n</Page>";

        var fix = Single(source, "UNO0002");

        Assert.Equal("Remove duplicate 'Text'", fix.Title);
        var fixedText = AssertFixSilences(source, fix, "UNO0002");
        Assert.Contains("<TextBlock Text=\"a\" />", fixedText);
    }

    // ---- fix 5: UNO0103, "change to a real enum member" ---------------------------------------

    [Fact]
    public void UNO0103_suggests_the_nearest_enum_member_and_the_fix_silences_it()
    {
        var source = Page("  <TextBlock Visibility=\"Collapsd\" />");

        var fix = Single(source, "UNO0103");

        Assert.Equal("Change to 'Collapsed'", fix.Title);
        Assert.True(fix.IsPreferred);
        var fixedText = AssertFixSilences(source, fix, "UNO0103");
        Assert.Contains("Visibility=\"Collapsed\"", fixedText);
    }

    [Fact]
    public void UNO0103_ranks_a_case_insensitive_exact_match_first_and_caps_the_list_at_three()
    {
        var source = Page("  <TextBlock Dock=\"left\" />");

        var fixes = FixesFor(source).Where(f => f.DiagnosticCode == "UNO0103").ToArray();

        Assert.Equal(
            new[] { "Change to 'Left'", "Change to 'Lef'", "Change to 'Leftt'" },
            fixes.Select(f => f.Title).ToArray());
        Assert.True(fixes[0].IsPreferred);
        Assert.All(fixes.Skip(1), f => Assert.False(f.IsPreferred));
        AssertFixSilences(source, fixes[0], "UNO0103");
    }

    [Fact]
    public void UNO0103_offers_nothing_when_no_member_is_within_edit_distance_two()
    {
        var source = Page("  <TextBlock Visibility=\"Nonsense\" />");

        Assert.Contains(Analyze(source), d => d.Code == "UNO0103");
        Assert.DoesNotContain(FixesFor(source), f => f.DiagnosticCode == "UNO0103");
    }

    [Fact]
    public void UNO0103_rewrites_only_the_offending_part_of_a_comma_separated_value()
    {
        var source = Page("  <TextBlock Dock=\"Center,Lefx\" />");

        var fix = FixesFor(source).First(f => f.DiagnosticCode == "UNO0103");

        Assert.Equal("Change to 'Left'", fix.Title);
        Assert.Contains("Dock=\"Center,Left\"", Apply(source, fix));
    }

    // ---- fix 6: UNO0102, "change to a real member" --------------------------------------------

    [Fact]
    public void UNO0102_suggests_the_nearest_instance_member()
    {
        var source = Page("  <TextBlock Tex=\"a\" />");

        var fix = Single(source, "UNO0102");

        Assert.Equal("Change to 'Text'", fix.Title);
        var fixedText = AssertFixSilences(source, fix, "UNO0102");
        Assert.Contains("<TextBlock Text=\"a\" />", fixedText);
    }

    [Fact]
    public void UNO0102_suggests_an_attached_property_in_owner_dot_name_form()
    {
        var source = Page("  <TextBlock Grid.Roww=\"1\" />");

        var fix = Single(source, "UNO0102");

        Assert.Equal("Change to 'Grid.Row'", fix.Title);
        Assert.Contains("Grid.Row=\"1\"", AssertFixSilences(source, fix, "UNO0102"));
    }

    [Fact]
    public void UNO0102_never_suggests_a_member_the_element_already_carries()
    {
        var source = Page("  <TextBlock Text=\"a\" Texx=\"b\" />");

        Assert.DoesNotContain(FixesFor(source), f => f.DiagnosticCode == "UNO0102");
    }

    [Fact]
    public void UNO0102_offers_nothing_when_nothing_is_close_enough()
    {
        var source = Page("  <TextBlock Wibble=\"a\" />");

        Assert.Contains(Analyze(source), d => d.Code == "UNO0102");
        Assert.DoesNotContain(FixesFor(source), f => f.DiagnosticCode == "UNO0102");
    }

    // ---- fix 7: UNO0001, end tags -------------------------------------------------------------

    [Fact]
    public void UNO0001_adds_a_closing_tag_for_an_element_that_has_none()
    {
        var source = Page("  <Grid>");

        var fix = Single(source, "UNO0001");

        Assert.Equal("Add closing tag </Grid>", fix.Title);
        Assert.DoesNotContain(Analyze(Apply(source, fix)), d => d.Code == "UNO0001");
    }

    [Fact]
    public void UNO0001_renames_a_mismatched_closing_tag()
    {
        var source = Page("  <Grid>\n  </Grod>");

        var fix = Single(source, "UNO0001");

        Assert.Equal("Rename closing tag to </Grid>", fix.Title);
        var fixedText = Apply(source, fix);
        Assert.Contains("</Grid>", fixedText);
        Assert.DoesNotContain(Analyze(fixedText), d => d.Code == "UNO0001");
    }

    // ---- what is deliberately NOT fixable -----------------------------------------------------

    [Fact]
    public void A_diagnostic_with_no_registered_fix_produces_nothing()
    {
        // UNO0003 (malformed markup extension), UNO0104 (duplicate x:Name) and UNO0204 (unknown
        // platform token) are all reported by the analyzers and all deliberately unfixed here.
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + XamlNamespace + "\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:andriod=\"http://uno.ui/andriod\">\n" +
            "  <TextBlock x:Name=\"A\" Text=\"{Binding Path=\" />\n" +
            "  <TextBlock x:Name=\"A\" />\n</Page>";

        var codes = Analyze(source).Select(d => d.Code).ToHashSet();
        Assert.Contains("UNO0003", codes);
        Assert.Contains("UNO0104", codes);
        Assert.Contains("UNO0204", codes);

        Assert.DoesNotContain(FixesFor(source), f => f.DiagnosticCode is "UNO0003" or "UNO0104" or "UNO0204");
    }

    // ---- range filtering ----------------------------------------------------------------------

    [Fact]
    public void Only_diagnostics_intersecting_the_request_range_are_offered()
    {
        var source = Page("  <TextBlock Visibility=\"Collapsd\" />\n  <TextBlock Dock=\"Lefx\" />");

        int first = source.IndexOf("Collapsd", StringComparison.Ordinal);
        var doc = XamlDocument.Parse(source);

        var atFirst = QuickFixProvider.GetFixes(doc, Project, new Span(first, 1));
        Assert.All(atFirst, f => Assert.Equal("Change to 'Collapsed'", f.Title));
        Assert.NotEmpty(atFirst);

        // A caret in the whitespace between the two elements touches neither diagnostic.
        int between = source.IndexOf("/>\n  <TextBlock Dock", StringComparison.Ordinal) + 3;
        Assert.Empty(QuickFixProvider.GetFixes(doc, Project, new Span(between, 0)));
    }

    // ---- robustness ---------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<")]
    [InlineData("</")]
    [InlineData("<<>>")]
    [InlineData("<Page")]
    [InlineData("<Page xmlns:android=\"http://uno.ui/android\"")]
    [InlineData("<Page mc:Ignorable=")]
    [InlineData("<a><b><c>")]
    [InlineData("not xml at all {Binding")]
    [InlineData("<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><TextBlock Visibility=\"")]
    public void Garbage_never_throws_at_any_range(string text)
    {
        var doc = XamlDocument.Parse(text);

        for (int offset = 0; offset <= text.Length; offset++)
        {
            QuickFixProvider.GetFixes(doc, Project, new Span(offset, 0));
            QuickFixProvider.GetFixes(doc, null, new Span(offset, Math.Max(0, text.Length - offset)));
        }

        // Ranges outside the document entirely are a client's prerogative too (a stale request
        // against a document that has since shrunk).
        QuickFixProvider.GetFixes(doc, Project, new Span(text.Length + 50, 10));
        QuickFixProvider.GetFixes(doc, Project, new Span(-5, 3));
    }

    [Fact]
    public void With_no_project_the_project_free_fixes_are_still_offered()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:android=\"http://uno.ui/android\">\n" +
            "  <TextBlock Text=\"a\" Text=\"b\" />\n</Page>";

        var fixes = QuickFixProvider.GetFixes(XamlDocument.Parse(source), null, WholeDocument(source));

        Assert.Contains(fixes, f => f.DiagnosticCode == "UNO0201");
        Assert.Contains(fixes, f => f.DiagnosticCode == "UNO0002");
    }

    [Fact]
    public void Every_offered_fix_names_a_code_the_published_diagnostics_actually_reported()
    {
        // The provider recomputes diagnostics itself; this pins that recomputation to the same
        // analyzer composition DiagnosticsPublisher publishes, so a fix can never be offered for
        // a diagnostic the user is not actually seeing.
        //
        // The fixture has mc:Ignorable="win" so UNO0202 (an
        // included-on-Windows prefix that IS ignorable) fires too - without it the "exact set"
        // assertion below pinned only six of the seven codes the provider can fix, and a
        // regression that silently stopped offering the UNO0202 fix would have gone unnoticed
        // here. The same "win" prefix carries UNO0203 as before (still bound to the wrong URI),
        // so nothing that was covered stopped being covered.
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + XamlNamespace + "\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:android=\"http://uno.ui/android\"\n" +
            "      xmlns:win=\"http://uno.ui/win\"\n" +
            "      mc:Ignorable=\"win\">\n" +
            "  <TextBlock Text=\"a\" Text=\"b\" Visibility=\"Collapsd\" />\n" +
            "  <TextBlock Tex=\"c\" />\n" +
            "  <Grid>\n</Page>";

        var reported = Analyze(source).Select(d => d.Code).ToHashSet();
        var offered = FixesFor(source).Select(f => f.DiagnosticCode).ToHashSet();

        Assert.NotEmpty(offered);
        Assert.All(offered, code => Assert.Contains(code, reported));
        Assert.Equal(
            new[] { "UNO0001", "UNO0002", "UNO0102", "UNO0103", "UNO0201", "UNO0202", "UNO0203" },
            offered.OrderBy(c => c, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Every_change_is_inside_the_document_and_the_set_is_disjoint()
    {
        var source =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:ios=\"http://uno.ui/ios\">\n" +
            "  <TextBlock Text=\"a\" Text=\"b\" />\n</Page>";

        foreach (var fix in FixesFor(source))
        {
            Assert.NotEmpty(fix.Changes);
            foreach (var change in fix.Changes)
            {
                Assert.InRange(change.Span.Start, 0, source.Length);
                Assert.InRange(change.Span.End, change.Span.Start, source.Length);
            }

            var ordered = fix.Changes.OrderBy(c => c.Span.Start).ToArray();
            for (int i = 1; i < ordered.Length; i++)
            {
                Assert.True(ordered[i - 1].Span.End <= ordered[i].Span.Start);
            }
        }
    }

    // A page whose root declares only what every test here needs; the body goes inside it.
    private static string Page(string body) =>
        "<Page xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\">\n" +
        body + "\n</Page>";
}
