using UnoLsp.Features.Diagnostics;
using UnoLsp.Metadata;
using UnoLsp.Parsing;
using UnoLsp.Tests.Metadata;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The metadata-driven diagnostics (UNO0101-UNO0105), exercised against the miniproject
/// fixture (source-only <c>Mini.App.Controls.Badge</c> and its attached <c>Pulse</c> DP) plus the
/// synthetic WinUI catalog from <see cref="TestCatalogs.WinUi"/> - the same pairing
/// <see cref="CompletionEngineTests"/> uses, so both halves of the feature set see the same
/// type surface.
/// </summary>
public class MetadataAnalyzerTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string MarkupCompat = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    // A restored project: the miniproject's source/XAML indexes plus the synthetic WinUI catalog.
    private static readonly Lazy<ProjectContext> LazyRestored = new(() =>
    {
        var context = BuildMiniproject();
        context.Assemblies = TestCatalogs.WinUi;
        return context;
    });

    // The same project with no restore yet - MetadataLoaded is false.
    private static readonly Lazy<ProjectContext> LazyDegraded = new(BuildMiniproject);

    private static ProjectContext BuildMiniproject() => new()
    {
        CsprojPath = Path.Combine(MiniprojectFixture.FixtureRoot, "Mini.csproj"),
        RootNamespace = "Mini.App",
        Sources = SourceIndex.Scan(MiniprojectFixture.FixtureFiles("*.cs")),
        Xaml = XamlIndex.Scan(MiniprojectFixture.FixtureFiles("*.xaml")),
    };

    // A root with the standard default/x/mc declarations plus whatever extra xmlns bindings a test
    // needs. `ignorable` is the mc:Ignorable list - irrelevant to THIS analyzer (UNO0201-0204 live
    // in UnoConditionalAnalyzer), but it keeps every test document honest Uno XAML.
    private static string DocWith(string extraXmlns, string ignorable, string body) =>
        "<Page x:Class=\"Mini.App.MainPage\"\n" +
        "      xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
        extraXmlns +
        "      mc:Ignorable=\"" + ignorable + "\">\n" +
        body + "\n</Page>";

    private static string Doc(string body) => DocWith(
        "      xmlns:controls=\"using:Mini.App.Controls\"\n" +
        "      xmlns:custom=\"using:Nobody.Knows.This\"\n" +
        "      xmlns:android=\"http://uno.ui/android\"\n" +
        "      xmlns:win=\"" + Presentation + "\"\n" +
        "      xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\"\n" +
        "      xmlns:tk=\"http://mycompany.com/schemas/toolkit\"\n",
        "android d",
        body);

    private static IReadOnlyList<XamlDiagnostic> Run(string text, ProjectContext? project) =>
        MetadataAnalyzer.Analyze(XamlDocument.Parse(text), project);

    private static IReadOnlyList<XamlDiagnostic> Restored(string body) => Run(Doc(body), LazyRestored.Value);

    private static string TextOf(string source, XamlDiagnostic d) => source.Substring(d.Span.Start, d.Span.Length);

    // ---- UNO0101: unknown element -------------------------------------------------------------

    [Fact]
    public void An_unknown_element_under_the_default_xmlns_is_a_warning_on_the_element_name()
    {
        var source = Doc("  <Grid><TextBloc /></Grid>");

        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0101");

        Assert.Equal(XamlDiagnosticSeverity.Warning, d.Severity);
        Assert.Equal("TextBloc", TextOf(source, d));
    }

    [Fact]
    public void Known_elements_produce_nothing()
    {
        Assert.Empty(Restored("  <Grid><TextBlock /></Grid>"));
    }

    // An Uno conditional prefix resolves to the same default WinUI set as the bare xmlns, so the
    // elements behind it are validated exactly like unprefixed ones.
    [Fact]
    public void An_unknown_element_behind_a_conditional_prefix_is_still_flagged()
    {
        Assert.Single(Restored("  <Grid><android:TextBloc /></Grid>"), x => x.Code == "UNO0101");
        Assert.Empty(Restored("  <Grid><android:TextBlock /></Grid>"));
    }

    // ---- UNO0102: unknown property ------------------------------------------------------------

    [Fact]
    public void An_unknown_property_on_a_known_element_is_a_warning_on_the_attribute_name()
    {
        var source = Doc("  <TextBlock Bogus=\"1\" />");

        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0102");

        Assert.Equal(XamlDiagnosticSeverity.Warning, d.Severity);
        Assert.Equal("Bogus", TextOf(source, d));
    }

    [Fact]
    public void Declared_inherited_and_event_members_are_all_accepted()
    {
        Assert.Empty(Restored("  <TextBlock Text=\"hi\" Width=\"10\" Tapped=\"OnTapped\" />"));
    }

    // Conditional-platform-prefixed attributes are NOT in this list any more - see the
    // "conditional-prefixed attributes" section below.
    [Fact]
    public void Directive_and_namespace_declaration_attributes_are_never_flagged()
    {
        Assert.Empty(Restored(
            "  <TextBlock x:Name=\"T\" x:Uid=\"U\" x:Load=\"True\"\n" +
            "             xmlns:local=\"using:Whatever\" mc:Ignorable=\"local\" />"));
    }

    // ---- UNO0102: attached properties ---------------------------------------------------------

    [Fact]
    public void A_valid_attached_property_is_silent_and_an_unknown_one_on_a_known_owner_is_flagged()
    {
        Assert.Empty(Restored("  <TextBlock Grid.Row=\"1\" />"));

        var source = Doc("  <TextBlock Grid.Bogus=\"1\" />");
        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0102");
        Assert.Equal("Grid.Bogus", TextOf(source, d));
    }

    [Fact]
    public void An_attached_property_on_an_unknown_owner_type_is_silent()
    {
        Assert.Empty(Restored("  <TextBlock UnknownType.X=\"1\" />"));
    }

    // Attached DPs declared by the project's own C# never reach the assembly catalog; they come
    // from SourceIndex, and must not be reported as unknown.
    [Fact]
    public void A_source_declared_attached_property_is_not_flagged()
    {
        Assert.Empty(Restored("  <TextBlock controls:Badge.Pulse=\"True\" />"));
    }

    // The other side of the same gate: a source-only owner's attached-DP list is syntactic and
    // incomplete, so a MISS there is not evidence of a mistake either.
    [Fact]
    public void An_unknown_attached_property_on_a_source_only_owner_is_silent()
    {
        Assert.Empty(Restored("  <TextBlock controls:Badge.Anything=\"True\" />"));
    }

    // ---- UNO0103: invalid enum value ----------------------------------------------------------

    [Fact]
    public void An_invalid_enum_literal_is_an_error_on_the_attribute_value()
    {
        var source = Doc("  <TextBlock Visibility=\"Sideways\" />");

        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0103");

        Assert.Equal(XamlDiagnosticSeverity.Error, d.Severity);
        Assert.Equal("Sideways", TextOf(source, d));
    }

    [Fact]
    public void A_valid_enum_literal_is_silent_and_the_match_is_case_sensitive()
    {
        Assert.Empty(Restored("  <TextBlock Visibility=\"Collapsed\" />"));
        Assert.Single(Restored("  <TextBlock Visibility=\"collapsed\" />"), x => x.Code == "UNO0103");
    }

    [Fact]
    public void An_enum_typed_attached_property_is_checked_too()
    {
        Assert.Empty(Restored("  <TextBlock Grid.Dock=\"Top\" />"));
        Assert.Single(Restored("  <TextBlock Grid.Dock=\"Sideways\" />"), x => x.Code == "UNO0103");
    }

    [Fact]
    public void A_markup_extension_or_escaped_or_empty_enum_value_is_never_flagged()
    {
        Assert.Empty(Restored("  <TextBlock Visibility=\"{Binding Vis}\" />"));
        Assert.Empty(Restored("  <TextBlock Visibility=\"{x:Bind Vis}\" />"));
        Assert.Empty(Restored("  <TextBlock Visibility=\"{}Sideways\" />"));
        Assert.Empty(Restored("  <TextBlock Visibility=\"\" />"));
    }

    // ---- UNO0102 / UNO0103: conditional-prefixed attributes -----------------------------------
    //
    // An Uno conditional prefix bound to the presentation URI or to a bare
    // "http://uno.ui/<platform>" URI names the same WinUI default set the bare xmlns does, so
    // `android:Visibility` IS `Visibility`, judged against the same element type. A conditional
    // prefix whose URI carries a "#using:" fragment names explicit CLR namespaces instead: only
    // the attached form (`prefix:Owner.Prop`) is unambiguous there, so the plain form stays silent.

    [Fact]
    public void An_invalid_enum_literal_behind_a_conditional_prefix_is_an_error_on_the_value()
    {
        var source = Doc("  <TextBlock android:Visibility=\"Sideways\" />");

        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0103");

        Assert.Equal(XamlDiagnosticSeverity.Error, d.Severity);
        Assert.Equal("Sideways", TextOf(source, d));
        Assert.Empty(Restored("  <TextBlock android:Visibility=\"Collapsed\" />"));
    }

    [Fact]
    public void An_unknown_property_behind_a_conditional_prefix_is_a_warning_on_the_attribute_name()
    {
        var source = DocWith("      xmlns:ios=\"http://uno.ui/ios\"\n", "ios", "  <TextBlock ios:Bogus=\"1\" />");

        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0102");

        Assert.Equal(XamlDiagnosticSeverity.Warning, d.Severity);
        Assert.Equal("ios:Bogus", TextOf(source, d));
    }

    // `win` is bound to the presentation URI itself (the Uno convention UNO0203 enforces) - the
    // same default set, read the same way as a bare "http://uno.ui/android".
    [Fact]
    public void A_known_property_behind_a_conditional_prefix_is_silent_and_an_unknown_one_is_flagged()
    {
        Assert.Empty(Restored("  <TextBlock win:Text=\"ok\" android:Text=\"droid\" />"));
        Assert.Single(Restored("  <TextBlock win:Bogus=\"1\" />"), x => x.Code == "UNO0102");
    }

    [Fact]
    public void An_attached_property_behind_a_conditional_prefix_resolves_its_owner_in_the_default_set()
    {
        Assert.Empty(Restored("  <TextBlock android:Grid.Row=\"1\" />"));

        var source = Doc("  <TextBlock android:Grid.Bogus=\"1\" />");
        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0102");
        Assert.Equal("android:Grid.Bogus", TextOf(source, d));

        Assert.Single(Restored("  <TextBlock android:Grid.Dock=\"Sideways\" />"), x => x.Code == "UNO0103");
    }

    // Unchanged from v1: a prefix that is not a conditional platform prefix, bound to a URI this
    // analyzer does not know, says nothing about the attributes behind it.
    [Fact]
    public void A_non_conditional_prefix_bound_to_a_foreign_uri_stays_silent()
    {
        Assert.Empty(Run(
            DocWith("      xmlns:foo=\"http://example.com/x\"\n", "foo", "  <TextBlock foo:Anything=\"1\" />"),
            LazyRestored.Value));
    }

    // A conditional prefix bound to something other than the presentation or an Uno URI is outside
    // the contract too - whatever that URI names, it is not the WinUI default set.
    [Fact]
    public void A_conditional_prefix_bound_to_a_non_uno_uri_stays_silent()
    {
        Assert.Empty(Run(
            DocWith(
                "      xmlns:android=\"http://example.com/x\"\n",
                "android",
                "  <TextBlock android:Bogus=\"1\" android:Grid.Bogus=\"1\" />"),
            LazyRestored.Value));
    }

    // A "#using:" conditional URI names explicit CLR namespaces, so a plain `android:Text` is
    // ambiguous (an instance member of this element, or something from those namespaces?) and
    // stays silent. Only the attached form is judged, with the owner looked up IN those
    // namespaces - and a source-only owner is held to the same no-verdict rule as `controls:Badge`
    // (its attached-DP list is syntactic and incomplete, so a miss is not evidence of a mistake).
    [Fact]
    public void Behind_a_using_conditional_uri_only_the_attached_form_is_judged()
    {
        const string Android = "      xmlns:android=\"http://uno.ui/android#using:Mini.App.Controls\"\n";

        Assert.Empty(Run(DocWith(Android, "android", "  <TextBlock android:Text=\"x\" />"), LazyRestored.Value));
        Assert.Empty(Run(DocWith(Android, "android", "  <TextBlock android:Badge.Pulse=\"True\" />"), LazyRestored.Value));
        Assert.Empty(Run(DocWith(Android, "android", "  <TextBlock android:Badge.Nope=\"1\" />"), LazyRestored.Value));
    }

    // The same path with a CATALOG-backed owner does reach a verdict.
    [Fact]
    public void Behind_a_using_conditional_uri_a_catalog_owner_is_judged_in_its_attached_form()
    {
        const string Ios = "      xmlns:ios=\"http://uno.ui/ios#using:Microsoft.UI.Xaml.Controls\"\n";

        Assert.Empty(Run(DocWith(Ios, "ios", "  <TextBlock ios:Grid.Row=\"1\" />"), LazyRestored.Value));
        Assert.Empty(Run(DocWith(Ios, "ios", "  <TextBlock ios:Bogus=\"1\" />"), LazyRestored.Value));

        var source = DocWith(Ios, "ios", "  <TextBlock ios:Grid.Bogus=\"1\" />");
        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0102");
        Assert.Equal("ios:Grid.Bogus", TextOf(source, d));

        Assert.Single(
            Run(DocWith(Ios, "ios", "  <TextBlock ios:Grid.Dock=\"Sideways\" />"), LazyRestored.Value),
            x => x.Code == "UNO0103");
    }

    [Fact]
    public void Conditional_prefixed_attribute_checks_stay_silent_when_metadata_is_not_loaded()
    {
        Assert.False(LazyDegraded.Value.MetadataLoaded);

        Assert.Empty(Run(
            DocWith(
                "      xmlns:android=\"http://uno.ui/android\"\n" +
                "      xmlns:ios=\"http://uno.ui/ios#using:Microsoft.UI.Xaml.Controls\"\n" +
                "      xmlns:win=\"" + Presentation + "\"\n",
                "android ios",
                "  <TextBlock android:Visibility=\"Sideways\" android:Bogus=\"1\" android:Grid.Bogus=\"1\"\n" +
                "             win:Bogus=\"1\" ios:Grid.Bogus=\"1\" ios:Grid.Dock=\"Sideways\" />"),
            LazyDegraded.Value));
    }

    // ---- UNO0104 / UNO0105: duplicate names and keys ------------------------------------------

    [Fact]
    public void A_duplicate_x_Name_is_an_error_on_the_second_occurrences_value()
    {
        var source = Doc("  <Grid><TextBlock x:Name=\"A\" /><TextBlock x:Name=\"A\" /></Grid>");

        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0104");

        Assert.Equal(XamlDiagnosticSeverity.Error, d.Severity);
        Assert.Equal("A", TextOf(source, d));
        // The SECOND one: the first x:Name="A" starts earlier in the document.
        Assert.True(d.Span.Start > source.IndexOf("x:Name=\"A\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Distinct_x_Names_are_clean_and_the_scope_is_the_whole_document()
    {
        Assert.Empty(Restored("  <Grid><TextBlock x:Name=\"A\" /><TextBlock x:Name=\"B\" /></Grid>"));

        // Different parents, same name - still a document-wide clash.
        Assert.Single(
            Restored("  <Grid><TextBlock x:Name=\"A\" /></Grid><Grid><TextBlock x:Name=\"A\" /></Grid>"),
            x => x.Code == "UNO0104");
    }

    // THE Uno conditional idiom - one named element per platform, exactly
    // one of which survives any given build - must not read as a clash.
    [Fact]
    public void The_same_x_Name_on_two_different_platform_variants_is_clean()
    {
        Assert.Empty(Restored(
            "  <Grid>\n" +
            "    <win:TextBlock x:Name=\"Title\" />\n" +
            "    <android:TextBlock x:Name=\"Title\" />\n" +
            "  </Grid>"));
    }

    [Fact]
    public void Two_variants_behind_the_SAME_platform_prefix_still_clash()
    {
        Assert.Single(
            Restored(
                "  <Grid>\n" +
                "    <android:TextBlock x:Name=\"T\" />\n" +
                "    <android:TextBlock x:Name=\"T\" />\n" +
                "  </Grid>"),
            x => x.Code == "UNO0104");
    }

    // Only a CONDITIONAL platform prefix buckets a name. An ordinary "using:" prefix does not -
    // both elements exist in every build, so the clash is real.
    [Fact]
    public void A_non_platform_prefix_does_not_create_a_separate_name_bucket()
    {
        Assert.Single(
            Restored("  <Grid><controls:Badge x:Name=\"A\" /><TextBlock x:Name=\"A\" /></Grid>"),
            x => x.Code == "UNO0104");
    }

    // Every template opens its own namescope, so the same name in two
    // sibling templates is legal - and reusing it is the normal way to write them.
    [Fact]
    public void The_same_x_Name_in_two_separate_template_namescopes_is_clean()
    {
        Assert.Empty(Restored(
            "  <Grid>\n" +
            "    <DataTemplate><TextBlock x:Name=\"Label\" /></DataTemplate>\n" +
            "    <DataTemplate><TextBlock x:Name=\"Label\" /></DataTemplate>\n" +
            "  </Grid>"));
    }

    [Fact]
    public void A_duplicate_inside_ONE_template_namescope_still_clashes()
    {
        Assert.Single(
            Restored("  <DataTemplate><TextBlock x:Name=\"L\" /><TextBlock x:Name=\"L\" /></DataTemplate>"),
            x => x.Code == "UNO0104");
    }

    // A template's own x:Name belongs to the namescope that CONTAINS it, not to the one it opens.
    [Fact]
    public void A_name_outside_a_template_and_the_same_name_inside_it_do_not_clash()
    {
        Assert.Empty(Restored(
            "  <Grid>\n" +
            "    <TextBlock x:Name=\"Label\" />\n" +
            "    <DataTemplate><TextBlock x:Name=\"Label\" /></DataTemplate>\n" +
            "  </Grid>"));
    }

    [Fact]
    public void A_duplicate_x_Key_under_the_same_parent_is_an_error_on_the_second_occurrences_value()
    {
        var source = Doc(
            "  <Grid.Resources>\n" +
            "    <TextBlock x:Key=\"K\" /><TextBlock x:Key=\"K\" />\n" +
            "  </Grid.Resources>");

        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0105");

        Assert.Equal(XamlDiagnosticSeverity.Error, d.Severity);
        Assert.Equal("K", TextOf(source, d));
        Assert.True(d.Span.Start > source.IndexOf("x:Key=\"K\"", StringComparison.Ordinal));
    }

    [Fact]
    public void The_same_x_Key_under_two_different_parents_is_clean()
    {
        Assert.Empty(Restored(
            "  <Grid><TextBlock x:Key=\"K\" /></Grid>\n" +
            "  <Grid><TextBlock x:Key=\"K\" /></Grid>"));
    }

    // ---- Gating -------------------------------------------------------------------------------

    [Fact]
    public void A_subtree_under_an_unknown_or_custom_xmlns_produces_nothing()
    {
        Assert.Empty(Restored("  <custom:Thing Bogus=\"1\"><TextBloc Nonsense=\"1\" /></custom:Thing>"));
        Assert.Empty(Restored("  <undeclared:Thing Bogus=\"1\"><TextBloc /></undeclared:Thing>"));
    }

    // ResolveXmlNamespace maps any URI that names no CLR namespace onto
    // the WinUI default set, so without an analyzer-side gate a third-party or designer vocabulary
    // would be measured against WinUI and reported unknown, element by element.
    [Fact]
    public void A_subtree_under_a_third_party_http_xmlns_produces_nothing()
    {
        Assert.Empty(Restored("  <tk:FancyWidget Whatever=\"1\"><TextBloc /></tk:FancyWidget>"));
    }

    [Fact]
    public void A_subtree_under_the_blend_designer_xmlns_produces_nothing()
    {
        Assert.Empty(Restored("  <d:Thing Nonsense=\"1\"><d:Inner /></d:Thing>"));
    }

    [Fact]
    public void Designer_prefixed_attributes_on_a_real_element_are_never_flagged()
    {
        Assert.Empty(Restored("  <TextBlock Text=\"real\" d:Text=\"design-time\" />"));
    }

    // Without a restore the CATALOG-backed codes stay silent, but the two
    // pure-syntax ones do not - a duplicate x:Name is a duplicate whether or not any assembly was
    // ever resolved, and it is exactly the kind of typo made while a first restore is still
    // running.
    [Fact]
    public void Only_the_metadata_driven_codes_stay_silent_when_metadata_is_not_loaded()
    {
        Assert.False(LazyDegraded.Value.MetadataLoaded);

        var codes = Run(
            Doc("  <Grid><TextBloc Bogus=\"1\" /><TextBlock x:Name=\"A\" /><TextBlock x:Name=\"A\" /></Grid>"),
            LazyDegraded.Value)
            .Select(d => d.Code)
            .ToList();

        Assert.Equal(new[] { "UNO0104" }, codes);
    }

    [Fact]
    public void Duplicate_x_key_is_reported_without_a_restore_too()
    {
        var codes = Run(
            Doc("  <Grid.Resources><SolidColorBrush x:Key=\"K\" /><SolidColorBrush x:Key=\"K\" /></Grid.Resources>"),
            LazyDegraded.Value)
            .Select(d => d.Code)
            .ToList();

        Assert.Equal(new[] { "UNO0105" }, codes);
    }

    [Fact]
    public void Duplicates_are_reported_even_with_no_project_at_all()
    {
        var codes = Run(
            Doc("  <Grid><TextBlock x:Name=\"A\" /><TextBlock x:Name=\"A\" /></Grid>"),
            null)
            .Select(d => d.Code)
            .ToList();

        Assert.Equal(new[] { "UNO0104" }, codes);
    }

    // Directive detection is XamlDirectives' shared rule, which accepts the
    // literal "x" in a document that declares no xmlns at all. This analyzer used to be the one
    // site WITHOUT that fallback, so a duplicate in a bare snippet went unreported here alone.
    // (Only the directives-only walk sees such a snippet at all: with a catalog, a root whose
    // prefix resolves to no URI still skips the whole tree, exactly as before.)
    [Fact]
    public void Duplicates_in_a_bare_snippet_with_no_xmlns_at_all_are_reported_too()
    {
        const string bare = "<Grid><TextBlock x:Name=\"A\" /><TextBlock x:Name=\"A\" /></Grid>";

        var codes = Run(bare, null).Select(d => d.Code).ToList();

        Assert.Equal(new[] { "UNO0104" }, codes);
        Assert.Empty(Run(bare, LazyRestored.Value));
    }

    [Fact]
    public void The_metadata_driven_codes_stay_silent_when_there_is_no_project_at_all()
    {
        Assert.Empty(Run(Doc("  <TextBloc Bogus=\"1\" />"), null));
    }

    // The namescope and platform-bucket scoping is the same in both modes - a fresh namescope
    // inside a template, and a conditional prefix bucketing the name by platform.
    [Fact]
    public void Directives_only_mode_keeps_the_namescope_and_platform_bucket_scoping()
    {
        Assert.Empty(Run(
            Doc("  <Grid>\n" +
                "    <DataTemplate><TextBlock x:Name=\"A\" /></DataTemplate>\n" +
                "    <DataTemplate><TextBlock x:Name=\"A\" /></DataTemplate>\n" +
                "    <win:TextBlock x:Name=\"B\" /><android:TextBlock x:Name=\"B\" />\n" +
                "  </Grid>"),
            LazyDegraded.Value));
    }

    // Property elements are skipped entirely - their name is a member reference, not a
    // type, and validating it needs a resolution path this analyzer does not have.
    [Fact]
    public void Property_elements_are_skipped_entirely()
    {
        Assert.Empty(Restored("  <Grid><Grid.RowDefinitions /></Grid>"));
        Assert.Empty(Restored("  <Grid><Grid.Bogus /></Grid>"));
    }

    // ---- UNO0102 / UNO0103 on a source-only element type --------------------------
    //
    // v1 exempted a source-only type's attributes entirely (see this test's own former name,
    // "Attributes_on_a_source_only_element_type_are_not_validated" - it asserted total silence).
    // The analyzer validates them against ProjectContext.EffectiveMembersOf: Badge's own members
    // (Label, Count) plus everything its base chain inherits once it reaches the catalog (Width,
    // from Control -> FrameworkElement). Renamed + flipped to the new truth.

    [Fact]
    public void Attributes_on_a_source_only_element_type_are_validated_against_its_effective_members()
    {
        // Label/Count are Badge's own; Width is inherited via Control -> FrameworkElement.
        Assert.Empty(Restored("  <controls:Badge Label=\"new\" Count=\"1\" Width=\"10\" />"));
    }

    [Fact]
    public void An_unknown_property_on_a_source_only_element_type_is_a_warning_on_the_attribute_name()
    {
        var source = Doc("  <controls:Badge Whatever=\"x\" />");

        var d = Assert.Single(Run(source, LazyRestored.Value), x => x.Code == "UNO0102");

        Assert.Equal(XamlDiagnosticSeverity.Warning, d.Severity);
        Assert.Equal("Whatever", TextOf(source, d));
    }

    // A source-only type's INHERITED enum member (reached through the catalog, not declared by
    // Badge itself) is still checked for a valid literal. TestCatalogs.WinUi's FrameworkElement
    // has no Visibility property, so this needs its own small catalog where it does - built here,
    // not by editing the shared TestCatalogs.WinUiFixtureSource.
    private static readonly Lazy<ProjectContext> LazyRestoredWithInheritedEnum = new(() =>
    {
        var context = BuildMiniproject();
        context.Assemblies = TestCatalogs.CatalogFrom(
            """
            namespace Microsoft.UI.Xaml
            {
                public class DependencyObject { }
                public class UIElement : DependencyObject { }
                public class FrameworkElement : UIElement
                {
                    public double Width { get; set; }
                    public Visibility Visibility { get; set; }
                }
                public enum Visibility { Visible, Collapsed }
            }
            namespace Microsoft.UI.Xaml.Controls
            {
                public class Control : Microsoft.UI.Xaml.FrameworkElement { }
                public class Page : Control { } // so the test document's own <Page> root resolves
            }
            """,
            "Synthetic.WinUI.InheritedEnum");
        return context;
    });

    [Fact]
    public void An_inherited_enum_member_on_a_source_only_element_type_accepts_a_valid_literal()
    {
        Assert.Empty(Run(
            Doc("  <controls:Badge Label=\"x\" Count=\"1\" Width=\"10\" Visibility=\"Collapsed\" />"),
            LazyRestoredWithInheritedEnum.Value));
    }

    [Fact]
    public void An_inherited_enum_member_on_a_source_only_element_type_rejects_an_invalid_literal()
    {
        var source = Doc("  <controls:Badge Visibility=\"Sideways\" />");

        var d = Assert.Single(
            Run(source, LazyRestoredWithInheritedEnum.Value), x => x.Code == "UNO0103");

        Assert.Equal(XamlDiagnosticSeverity.Error, d.Severity);
        Assert.Equal("Sideways", TextOf(source, d));
    }

    // ---- UNO0103 on a SOURCE member's verbatim type text -----------------
    //
    // A source member carries the syntactic type text the .cs file spells, not a resolved CLR
    // name, so "is this member enum-typed?" goes through MetadataCatalog.ResolveEnumType. The
    // shapes below are exactly its three branches - see TestCatalogs.GaugeSource for the fixture.

    // Gauge (Fade: unqualified "Visibility", Foreign: qualified "Probe.Models.Visibility",
    // Dial: "Mode") against the shared WinUI catalog, whose only "Visibility" is the WinUI enum.
    private static readonly Lazy<ProjectContext> LazyGauge =
        new(() => TestCatalogs.ProjectFrom(TestCatalogs.WinUi, ("Gauge.cs", TestCatalogs.GaugeSource)));

    // The same source, against a catalog that declares TWO WinUI enums named "Mode".
    private static readonly Lazy<ProjectContext> LazyGaugeAmbiguousMode = new(() =>
        TestCatalogs.ProjectFrom(
            TestCatalogs.CatalogFrom(
                """
                namespace Microsoft.UI.Xaml
                {
                    public class DependencyObject { }
                    public class UIElement : DependencyObject { }
                    public class FrameworkElement : UIElement { public double Width { get; set; } }
                }
                namespace Microsoft.UI.Xaml.Controls
                {
                    public class Control : Microsoft.UI.Xaml.FrameworkElement { }
                    public class Page : Control { } // so the test document's own <Page> root resolves
                    public enum Mode { Compact, Expanded }
                }
                namespace Microsoft.UI.Xaml.Media
                {
                    public enum Mode { Fast, Slow }
                }
                """,
                "Synthetic.WinUI.AmbiguousMode"),
            ("Gauge.cs", TestCatalogs.GaugeSource)));

    [Fact]
    public void A_source_member_typed_with_an_unqualified_enum_name_accepts_a_valid_literal()
    {
        Assert.Empty(Run(Doc("  <controls:Gauge Fade=\"Collapsed\" />"), LazyGauge.Value));
    }

    [Fact]
    public void A_source_member_typed_with_an_unqualified_enum_name_rejects_an_invalid_literal()
    {
        var source = Doc("  <controls:Gauge Fade=\"Sideways\" />");

        var d = Assert.Single(Run(source, LazyGauge.Value), x => x.Code == "UNO0103");

        Assert.Equal(XamlDiagnosticSeverity.Error, d.Severity);
        Assert.Equal("Sideways", TextOf(source, d));
    }

    // A regression test. "Probe.Models.Visibility" is this project's own
    // enum; it shares a simple name with Microsoft.UI.Xaml.Visibility and nothing else. The old
    // simple-name fallback matched it against WinUI's and reported every one of ITS members as an
    // invalid literal - a false UNO0103 Error on correct code.
    [Fact]
    public void A_source_member_typed_with_a_qualified_non_catalog_enum_name_is_never_judged()
    {
        Assert.Empty(Run(Doc("  <controls:Gauge Foreign=\"Sideways\" />"), LazyGauge.Value));
        Assert.Empty(Run(Doc("  <controls:Gauge Foreign=\"Anything\" />"), LazyGauge.Value));
    }

    // Two WinUI enums named "Mode" make the unqualified spelling genuinely ambiguous: no verdict.
    [Fact]
    public void A_source_member_whose_unqualified_enum_name_is_ambiguous_is_never_judged()
    {
        Assert.Empty(Run(Doc("  <controls:Gauge Dial=\"Nonsense\" />"), LazyGaugeAmbiguousMode.Value));
    }

    // The members themselves still resolve, whatever their type text does - an unresolvable member
    // TYPE silences UNO0103 only, never UNO0102.
    [Fact]
    public void A_source_member_with_an_unresolvable_type_is_still_a_known_member()
    {
        Assert.Empty(Run(Doc("  <controls:Gauge Fade=\"Visible\" Foreign=\"x\" Dial=\"y\" />"), LazyGauge.Value));

        var source = Doc("  <controls:Gauge Nonesuch=\"x\" />");
        var d = Assert.Single(Run(source, LazyGauge.Value), x => x.Code == "UNO0102");
        Assert.Equal("Nonesuch", TextOf(source, d));
    }

    // The whole-pass DirectivesOnly gate (unchanged) still applies before a source-only element's
    // attributes are ever reached - no restore yet means no verdict, exactly as for a catalog type.
    [Fact]
    public void Attributes_on_a_source_only_element_type_stay_silent_when_metadata_is_not_loaded()
    {
        Assert.False(LazyDegraded.Value.MetadataLoaded);
        Assert.Empty(Run(Doc("  <controls:Badge Whatever=\"x\" />"), LazyDegraded.Value));
    }

    // ---- Robustness ---------------------------------------------------------------------------

    [Fact]
    public void Malformed_and_empty_documents_never_throw()
    {
        Assert.Empty(Run(string.Empty, LazyRestored.Value));
        Assert.Empty(Run("not xaml at all", LazyRestored.Value));
        Run(Doc("  <Grid><TextBlock Text=</Grid>"), LazyRestored.Value);
        Run("<Page xmlns=\"" + Presentation + "\"><Grid", LazyRestored.Value);
    }
}
