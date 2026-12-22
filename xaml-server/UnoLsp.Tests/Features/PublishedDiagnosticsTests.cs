using UnoLsp.Features.Diagnostics;
using UnoLsp.Metadata;
using UnoLsp.Parsing;
using UnoLsp.Server;
using UnoLsp.Tests.Metadata;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The composed analyzer set - what a user actually sees in the Problems panel - exercised
/// through <see cref="DiagnosticsPublisher.Analyze"/>, the same method the LSP publish path calls.
///
/// The load-bearing test here is the acceptance one: a stock, correct Uno-style page must produce
/// ZERO diagnostics. A false-positive storm on ordinary markup is the single failure mode that
/// would make this whole feature worse than not shipping it, because it trains the user to
/// ignore every squiggle including the true ones.
/// </summary>
public class PublishedDiagnosticsTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string MarkupCompat = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    private static readonly Lazy<ProjectContext> LazyRestored = new(() =>
    {
        var context = BuildMiniproject();
        context.Assemblies = TestCatalogs.WinUi;
        return context;
    });

    private static readonly Lazy<ProjectContext> LazyDegraded = new(BuildMiniproject);

    private static ProjectContext BuildMiniproject() => new()
    {
        CsprojPath = Path.Combine(MiniprojectFixture.FixtureRoot, "Mini.csproj"),
        RootNamespace = "Mini.App",
        Sources = SourceIndex.Scan(MiniprojectFixture.FixtureFiles("*.cs")),
        Xaml = XamlIndex.Scan(MiniprojectFixture.FixtureFiles("*.xaml")),
    };

    private static IReadOnlyList<XamlDiagnostic> Analyze(string text, ProjectContext? project) =>
        DiagnosticsPublisher.Analyze(XamlDocument.Parse(text), project);

    private static string Describe(IEnumerable<XamlDiagnostic> diagnostics) =>
        string.Join("; ", diagnostics.Select(d => d.Code + " " + d.Message));

    // ---- Acceptance: a clean page produces nothing --------------------------------------------

    [Fact]
    public void The_miniproject_page_fixture_produces_no_diagnostics_at_all()
    {
        string text = File.ReadAllText(Path.Combine(MiniprojectFixture.FixtureRoot, "MainPage.xaml"));

        var diagnostics = Analyze(text, LazyRestored.Value);

        Assert.True(diagnostics.Count == 0, Describe(diagnostics));
    }

    [Fact]
    public void A_stock_uno_conditional_page_produces_no_diagnostics_at_all()
    {
        string text =
            "<Page x:Class=\"Mini.App.MainPage\"\n" +
            "      xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + XamlNamespace + "\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:controls=\"using:Mini.App.Controls\"\n" +
            "      xmlns:win=\"" + Presentation + "\"\n" +
            "      xmlns:android=\"http://uno.ui/android\"\n" +
            "      xmlns:ios=\"http://uno.ui/ios\"\n" +
            "      mc:Ignorable=\"android ios\">\n" +
            "  <Grid>\n" +
            "    <Grid.RowDefinitions />\n" +
            "    <TextBlock x:Name=\"Title\" Text=\"{StaticResource AccentBrush}\"\n" +
            "               Visibility=\"Collapsed\" Grid.Row=\"0\" IsHitTestVisible=\"True\" />\n" +
            "    <win:TextBlock Text=\"Windows only\" />\n" +
            "    <android:TextBlock Text=\"Android only\" />\n" +
            "    <controls:Badge Label=\"new\" controls:Badge.Pulse=\"True\" />\n" +
            "  </Grid>\n" +
            "</Page>";

        var diagnostics = Analyze(text, LazyRestored.Value);

        Assert.True(diagnostics.Count == 0, Describe(diagnostics));
    }

    // The canonical designer-tooling page: Blend's "d" vocabulary marked ignorable, plus its
    // design-time-only attributes. Every real Uno/WinUI page scaffolded by the tooling looks like
    // this, so a single false positive here would fire on essentially every document in existence.
    [Fact]
    public void The_canonical_designer_page_pattern_produces_no_diagnostics_at_all()
    {
        string text =
            "<Page x:Class=\"Mini.App.MainPage\"\n" +
            "      xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + XamlNamespace + "\"\n" +
            "      xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      mc:Ignorable=\"d\"\n" +
            "      d:DesignHeight=\"800\" d:DesignWidth=\"400\">\n" +
            "  <Grid>\n" +
            "    <TextBlock Text=\"Hello\" d:Text=\"Design-time text\" />\n" +
            "    <d:DesignOnlyThing Whatever=\"1\" />\n" +
            "  </Grid>\n" +
            "</Page>";

        var diagnostics = Analyze(text, LazyRestored.Value);

        Assert.True(diagnostics.Count == 0, Describe(diagnostics));
    }

    // ---- Which analyzers run when -------------------------------------------------------------

    [Fact]
    public void Wellformedness_and_uno_rules_run_with_no_project_at_all()
    {
        const string text = """<Page xmlns:android="http://uno.ui/android"><Grid x:Name="A" x:Name="B"></Page>""";

        var codes = Analyze(text, null).Select(d => d.Code).ToList();

        Assert.Contains("UNO0001", codes); // missing end tag (well-formedness)
        Assert.Contains("UNO0002", codes); // duplicate attribute (well-formedness)
        Assert.Contains("UNO0201", codes); // conditional prefix without mc:Ignorable
    }

    [Fact]
    public void The_metadata_pass_stays_silent_until_a_restore_has_landed()
    {
        string text =
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <TextBloc Bogus=\"1\" />\n" +
            "</Page>";

        Assert.False(LazyDegraded.Value.MetadataLoaded);
        Assert.Empty(Analyze(text, LazyDegraded.Value));

        var codes = Analyze(text, LazyRestored.Value).Select(d => d.Code).ToList();
        Assert.Contains("UNO0101", codes);
    }

    // A document that goes clean must analyze to an EMPTY list - that empty publish is exactly
    // what clears the stale squiggles in the editor.
    [Fact]
    public void A_document_that_is_fixed_analyzes_to_an_empty_list()
    {
        string broken =
            "<Page xmlns=\"" + Presentation + "\"><TextBloc /></Page>";
        string fixedUp =
            "<Page xmlns=\"" + Presentation + "\"><TextBlock /></Page>";

        Assert.NotEmpty(Analyze(broken, LazyRestored.Value));
        Assert.Empty(Analyze(fixedUp, LazyRestored.Value));
    }

    [Fact]
    public void All_three_analyzers_contribute_to_one_combined_list()
    {
        string text =
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\"\n" +
            "      xmlns:android=\"http://uno.ui/android\">\n" +
            "  <TextBlock Text=\"a\" Text=\"b\" Visibility=\"Sideways\" />\n" +
            "</Page>";

        var codes = Analyze(text, LazyRestored.Value).Select(d => d.Code).ToList();

        Assert.Contains("UNO0002", codes); // WellFormednessAnalyzer
        Assert.Contains("UNO0201", codes); // UnoConditionalAnalyzer
        Assert.Contains("UNO0103", codes); // MetadataAnalyzer
    }
}
