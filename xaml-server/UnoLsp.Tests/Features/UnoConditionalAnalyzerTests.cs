using UnoLsp.Features.Diagnostics;
using UnoLsp.Parsing;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The Uno platform-conditional namespace rules (UNO0201-UNO0204). Pure: no project context,
/// no metadata - every rule is decided from the document's own xmlns/mc:Ignorable declarations.
/// </summary>
public class UnoConditionalAnalyzerTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string MarkupCompat = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    private static IReadOnlyList<XamlDiagnostic> Run(string s) => UnoConditionalAnalyzer.Analyze(XamlDocument.Parse(s));

    private static string TextOf(string source, XamlDiagnostic d) => source.Substring(d.Span.Start, d.Span.Length);

    // ---- The four rules --------------------------------------------------------------

    [Fact]
    public void Android_prefix_without_ignorable_is_error()
    {
        var d = Run("""<Page xmlns:android="http://uno.ui/android"><android:TextBlock /></Page>""");
        Assert.Contains(d, x => x.Code == "UNO0201");
    }

    [Fact]
    public void Android_prefix_with_ignorable_is_clean()
    {
        var d = Run("""
            <Page xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
                  xmlns:android="http://uno.ui/android" mc:Ignorable="android"><android:TextBlock /></Page>
            """);
        Assert.DoesNotContain(d, x => x.Code == "UNO0201");
    }

    [Fact]
    public void Win_prefix_in_ignorable_is_error()
    {
        var d = Run("""
            <Page xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
                  xmlns:win="http://schemas.microsoft.com/winfx/2006/xaml/presentation" mc:Ignorable="win" />
            """);
        Assert.Contains(d, x => x.Code == "UNO0202");
    }

    [Fact]
    public void Win_prefix_wrong_uri_is_error()
    {
        var d = Run("""<Page xmlns:win="http://uno.ui/win" />""");
        Assert.Contains(d, x => x.Code == "UNO0203");
    }

    // ---- Severities ---------------------------------------------------------------------------

    [Fact]
    public void The_three_declaration_rules_are_errors_and_the_unknown_platform_rule_is_a_hint()
    {
        Assert.All(
            Run("""<Page xmlns:android="http://uno.ui/android" xmlns:win="http://uno.ui/win" />"""),
            x => Assert.Equal(
                x.Code == "UNO0204" ? XamlDiagnosticSeverity.Hint : XamlDiagnosticSeverity.Error,
                x.Severity));
    }

    // ---- The rule is about the DECLARATION, not about usage ---------------------------

    [Fact]
    public void A_declared_but_never_used_excluded_prefix_still_requires_ignorable()
    {
        var d = Run("""<Page xmlns:android="http://uno.ui/android"><TextBlock /></Page>""");

        Assert.Contains(d, x => x.Code == "UNO0201");
    }

    [Fact]
    public void UNO0201_fires_once_per_prefix_not_once_per_usage()
    {
        var d = Run("""
            <Page xmlns:android="http://uno.ui/android">
              <android:TextBlock /><android:TextBlock /><android:TextBlock />
            </Page>
            """);

        Assert.Single(d, x => x.Code == "UNO0201");
    }

    // ---- Spans --------------------------------------------------------------------------------

    [Fact]
    public void UNO0201_span_is_the_whole_xmlns_declaration_attribute()
    {
        const string source = """<Page xmlns:ios="http://uno.ui/ios"><ios:TextBlock /></Page>""";

        var d = Assert.Single(Run(source), x => x.Code == "UNO0201");

        Assert.Equal("xmlns:ios=\"http://uno.ui/ios\"", TextOf(source, d));
    }

    [Fact]
    public void UNO0202_span_is_the_whole_xmlns_declaration_attribute()
    {
        string source =
            "<Page xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:win=\"" + Presentation + "\" mc:Ignorable=\"win\" />";

        var d = Assert.Single(Run(source), x => x.Code == "UNO0202");

        Assert.Equal("xmlns:win=\"" + Presentation + "\"", TextOf(source, d));
    }

    [Fact]
    public void UNO0203_span_is_the_whole_xmlns_declaration_attribute()
    {
        const string source = """<Page xmlns:win="http://uno.ui/win" />""";

        var d = Assert.Single(Run(source), x => x.Code == "UNO0203");

        Assert.Equal("xmlns:win=\"http://uno.ui/win\"", TextOf(source, d));
    }

    [Fact]
    public void UNO0204_span_is_the_xmlns_value_inside_the_quotes()
    {
        const string source = """<Page xmlns:nintendo="http://uno.ui/nintendo" />""";

        var d = Assert.Single(Run(source), x => x.Code == "UNO0204");

        Assert.Equal("http://uno.ui/nintendo", TextOf(source, d));
        Assert.Equal(XamlDiagnosticSeverity.Hint, d.Severity);
    }

    // ---- UNO0204: known platform tokens are not hinted ----------------------------------------

    [Fact]
    public void A_known_platform_token_produces_no_unknown_platform_hint()
    {
        var d = Run("""
            <Page xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
                  xmlns:android="http://uno.ui/android"
                  xmlns:not_win="http://uno.ui/not_win" mc:Ignorable="android not_win" />
            """);

        Assert.DoesNotContain(d, x => x.Code == "UNO0204");
    }

    [Fact]
    public void An_uno_conditional_uri_with_a_using_fragment_is_matched_on_its_platform_token()
    {
        var d = Run("""
            <Page xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
                  xmlns:android="http://uno.ui/android#using:Mini.App.Droid" mc:Ignorable="android" />
            """);

        Assert.Empty(d);
    }

    // ---- Clean documents ----------------------------------------------------------------------

    [Fact]
    public void A_correctly_declared_conditional_page_is_clean()
    {
        var d = Run("""
            <Page xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                  xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                  xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
                  xmlns:win="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                  xmlns:android="http://uno.ui/android"
                  xmlns:ios="http://uno.ui/ios"
                  mc:Ignorable="android ios">
              <win:TextBlock Text="Windows" />
              <android:TextBlock Text="Android" />
            </Page>
            """);

        Assert.Empty(d);
    }

    [Fact]
    public void A_page_with_no_conditional_prefixes_at_all_is_clean()
    {
        var d = Run("""
            <Page xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                  xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                  xmlns:controls="using:Mini.App.Controls">
              <Grid><TextBlock x:Name="Title" /><controls:Badge /></Grid>
            </Page>
            """);

        Assert.Empty(d);
    }

    // ---- Robustness ---------------------------------------------------------------------------

    [Fact]
    public void Malformed_and_empty_documents_never_throw()
    {
        Assert.Empty(Run(string.Empty));
        Assert.Empty(Run("not xaml at all"));
        Run("<Page xmlns:android=\"http://uno.ui/android\"><Grid></Page>"); // unbalanced, must not throw
        Run("<Page xmlns:android=");                                        // truncated declaration
    }

    // A nested element may re-declare the same prefix; each declaration is judged in its own
    // scope, so an ancestor's mc:Ignorable still covers a redeclaration underneath it.
    [Fact]
    public void A_redeclaration_under_an_ignorable_ancestor_is_clean()
    {
        var d = Run("""
            <Page xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
                  xmlns:android="http://uno.ui/android" mc:Ignorable="android">
              <Grid xmlns:android="http://uno.ui/android"><android:TextBlock /></Grid>
            </Page>
            """);

        Assert.Empty(d);
    }
}
