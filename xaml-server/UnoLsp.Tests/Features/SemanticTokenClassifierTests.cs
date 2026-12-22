using UnoLsp.Features.SemanticTokens;
using UnoLsp.Metadata;
using UnoLsp.Parsing;
using UnoLsp.Tests.Metadata;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The classifier's whole job is to say something the TextMate grammar cannot: which
/// tag names are really types, which of those come from a NuGet package rather than this project's
/// own source, which attribute names are really members, and which literals are really enum
/// members or resource keys. Everything it cannot prove, it must stay silent about - an emitted
/// token OVERRIDES the grammar's color, so a wrong one is strictly worse than none.
///
/// Exercised against the same two rungs of the degradation ladder the completion tests use: the
/// miniproject fixture with the synthetic WinUI catalog standing in for a restore, and the same
/// project with <see cref="ProjectContext.Assemblies"/> still null.
/// </summary>
public class SemanticTokenClassifierTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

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

    private static string Doc(string body) =>
        "<Page x:Class=\"Mini.App.MainPage\"\n" +
        "      xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:controls=\"using:Mini.App.Controls\"\n" +
        "      xmlns:android=\"http://uno.ui/android\">\n" +
        body + "\n</Page>";

    private static IReadOnlyList<XamlSemanticToken> Classify(string text, ProjectContext? project) =>
        SemanticTokenClassifier.Classify(XamlDocument.Parse(text), project);

    private static IReadOnlyList<XamlSemanticToken> Restored(string text) => Classify(text, LazyRestored.Value);

    /// <summary>The one token that starts exactly at <paramref name="needle"/>'s first occurrence
    /// at or after <paramref name="from"/>, asserting it covers the needle exactly.</summary>
    private static XamlSemanticToken TokenAt(
        string text, IReadOnlyList<XamlSemanticToken> tokens, string needle, int from = 0)
    {
        int start = Offset(text, needle, from);
        var token = Assert.Single(tokens, t => t.Span.Start == start);
        Assert.Equal(needle.Length, token.Span.Length);
        return token;
    }

    private static void AssertNoTokenOver(
        string text, IReadOnlyList<XamlSemanticToken> tokens, string needle, int from = 0)
    {
        int start = Offset(text, needle, from);
        int end = start + needle.Length;
        Assert.DoesNotContain(tokens, t => t.Span.Start < end && start < t.Span.Start + t.Span.Length);
    }

    private static int Offset(string text, string needle, int from = 0)
    {
        int start = text.IndexOf(needle, from, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{needle}' does not occur in the fixture document at or after {from}.");
        return start;
    }

    private static string TextOf(string text, XamlSemanticToken token) =>
        text.Substring(token.Span.Start, token.Span.Length);

    // ---- Rule 1: element names ---------------------------------------------------------------

    [Fact]
    public void Catalog_element_local_name_is_a_class_from_the_default_library()
    {
        var text = Doc("  <TextBlock />");

        var token = TokenAt(text, Restored(text), "TextBlock");

        Assert.Equal(XamlTokenType.Class, token.Type);
        Assert.Equal(XamlTokenModifier.DefaultLibrary, token.Modifiers);
    }

    [Fact]
    public void Source_control_element_is_a_class_without_the_default_library_modifier()
    {
        var text = Doc("  <controls:Badge />");
        var tokens = Restored(text);

        var token = TokenAt(text, tokens, "Badge");

        Assert.Equal(XamlTokenType.Class, token.Type);
        Assert.Equal(XamlTokenModifier.None, token.Modifiers);

        // Rule 1/4: the xmlns prefix is the grammar's business, not the server's.
        AssertNoTokenOver(text, tokens, "controls", Offset(text, "<controls:Badge"));
    }

    [Fact]
    public void Both_the_start_and_the_end_tag_name_are_classified()
    {
        var text = Doc("  <TextBlock></TextBlock>");

        var tokens = Restored(text).Where(t => TextOf(text, t) == "TextBlock").ToArray();

        Assert.Equal(2, tokens.Length);
        Assert.All(tokens, t => Assert.Equal(XamlTokenType.Class, t.Type));
    }

    [Fact]
    public void An_element_the_project_cannot_resolve_produces_no_token()
    {
        var text = Doc("  <Nonesuch />");

        AssertNoTokenOver(text, Restored(text), "Nonesuch");
    }

    [Fact]
    public void Property_element_is_an_owner_class_plus_a_property()
    {
        var text = Doc("  <Grid>\n    <Grid.RowDefinitions />\n  </Grid>");
        var tokens = Restored(text);
        int propertyElement = Offset(text, "Grid.RowDefinitions");

        var owner = TokenAt(text, tokens, "Grid", propertyElement);
        var property = TokenAt(text, tokens, "RowDefinitions", propertyElement);

        Assert.Equal(XamlTokenType.Class, owner.Type);
        Assert.Equal(XamlTokenModifier.DefaultLibrary, owner.Modifiers);
        Assert.Equal(XamlTokenType.Property, property.Type);
        Assert.Equal(XamlTokenModifier.None, property.Modifiers);
    }

    [Fact]
    public void Property_element_whose_property_half_does_not_resolve_produces_no_token_at_all()
    {
        var text = Doc("  <Grid>\n    <Grid.Nonesuch />\n  </Grid>");
        var tokens = Restored(text);

        AssertNoTokenOver(text, tokens, "Grid.Nonesuch");
    }

    // ---- Rule 2: attribute names -------------------------------------------------------------

    [Fact]
    public void Resolved_instance_property_attribute_is_a_property()
    {
        var text = Doc("  <TextBlock Text=\"hi\" />");

        var token = TokenAt(text, Restored(text), "Text", Offset(text, "Text=\"hi\""));

        Assert.Equal(XamlTokenType.Property, token.Type);
    }

    [Fact]
    public void Resolved_event_attribute_is_an_event()
    {
        var text = Doc("  <TextBlock Tapped=\"OnTapped\" />");

        var token = TokenAt(text, Restored(text), "Tapped");

        Assert.Equal(XamlTokenType.Event, token.Type);
    }

    [Fact]
    public void Attached_property_attribute_is_an_owner_class_plus_a_property()
    {
        var text = Doc("  <TextBlock Grid.Row=\"0\" />");
        var tokens = Restored(text);

        var owner = TokenAt(text, tokens, "Grid");
        var property = TokenAt(text, tokens, "Row");

        Assert.Equal(XamlTokenType.Class, owner.Type);
        Assert.Equal(XamlTokenModifier.DefaultLibrary, owner.Modifiers);
        Assert.Equal(XamlTokenType.Property, property.Type);
    }

    [Fact]
    public void Directive_and_xmlns_attribute_names_are_never_classified()
    {
        var text = Doc("  <TextBlock x:Name=\"Title\" />");
        var tokens = Restored(text);

        AssertNoTokenOver(text, tokens, "Name", Offset(text, "x:Name"));
        AssertNoTokenOver(text, tokens, "x:Class");

        // The whole xmlns block: prefixes, the "xmlns" keyword, and the URIs behind them.
        int blockStart = Offset(text, "xmlns=");
        int blockEnd = Offset(text, "\">\n", blockStart);
        Assert.DoesNotContain(tokens, t => t.Span.Start >= blockStart && t.Span.Start < blockEnd);
    }

    [Fact]
    public void Conditional_prefixed_attribute_reads_like_an_unprefixed_one()
    {
        var text = Doc("  <TextBlock android:Visibility=\"Collapsed\" />");
        var tokens = Restored(text);

        Assert.Equal(XamlTokenType.Property, TokenAt(text, tokens, "Visibility").Type);
        Assert.Equal(XamlTokenType.EnumMember, TokenAt(text, tokens, "Collapsed").Type);
    }

    [Fact]
    public void Conditional_prefix_bound_to_something_other_than_the_default_set_is_not_classified()
    {
        // "ios" is a conditional platform prefix, but here it names CLR namespaces rather than
        // standing in for the presentation namespace, so "ios:Visibility" is ambiguous: silence.
        var text =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:ios=\"using:Mini.App.Controls\">\n" +
            "  <TextBlock ios:Visibility=\"Collapsed\" />\n</Page>";

        var tokens = Restored(text);

        AssertNoTokenOver(text, tokens, "Visibility");
        AssertNoTokenOver(text, tokens, "Collapsed");
    }

    // A source-only custom control's members are the set
    // ProjectContext.EffectiveMembersOf reports - its own declarations PLUS everything its base
    // chain inherits once that chain reaches the catalog. Badge is `: Control`, so Width comes
    // from FrameworkElement. Before this fix the classifier saw only Badge's own declarations and
    // left Width uncolored, while MetadataAnalyzer was already accepting it as a real member.
    [Fact]
    public void Inherited_property_on_a_source_only_element_type_is_a_property()
    {
        var text = Doc("  <controls:Badge Label=\"new\" Width=\"10\" />");
        var tokens = Restored(text);

        Assert.Equal(XamlTokenType.Property, TokenAt(text, tokens, "Label").Type);
        Assert.Equal(XamlTokenType.Property, TokenAt(text, tokens, "Width").Type);
    }

    [Fact]
    public void An_unknown_attribute_on_a_source_only_element_type_is_still_not_classified()
    {
        var text = Doc("  <controls:Badge Nonesuch=\"x\" />");

        AssertNoTokenOver(text, Restored(text), "Nonesuch");
    }

    // ---- Rule 3: attribute values ------------------------------------------------------------

    [Fact]
    public void Enum_typed_property_with_a_matching_literal_is_an_enum_member()
    {
        var text = Doc("  <TextBlock Visibility=\"Collapsed\" />");

        var token = TokenAt(text, Restored(text), "Collapsed");

        Assert.Equal(XamlTokenType.EnumMember, token.Type);
    }

    [Fact]
    public void Enum_typed_property_with_a_literal_that_is_not_a_member_produces_no_value_token()
    {
        var text = Doc("  <TextBlock Visibility=\"Nonesuch\" />");

        AssertNoTokenOver(text, Restored(text), "Nonesuch");
    }

    // A SOURCE member's type text is verbatim syntax, so the exact-full-name
    // lookup this used to do could never hit. MetadataCatalog.ResolveEnumType - shared with the
    // analyzer and the completion engine - resolves the unqualified "Visibility" (Gauge.Fade) and
    // refuses the qualified, non-catalog "Probe.Models.Visibility" (Gauge.Foreign).
    private static readonly Lazy<ProjectContext> LazyGauge =
        new(() => TestCatalogs.ProjectFrom(TestCatalogs.WinUi, ("Gauge.cs", TestCatalogs.GaugeSource)));

    [Fact]
    public void Source_member_typed_with_an_unqualified_enum_name_classifies_its_literal()
    {
        var text = Doc("  <controls:Gauge Fade=\"Collapsed\" />");
        var tokens = Classify(text, LazyGauge.Value);

        Assert.Equal(XamlTokenType.Property, TokenAt(text, tokens, "Fade").Type);
        Assert.Equal(XamlTokenType.EnumMember, TokenAt(text, tokens, "Collapsed").Type);
    }

    [Fact]
    public void Source_member_typed_with_a_qualified_non_catalog_enum_name_classifies_no_literal()
    {
        var text = Doc("  <controls:Gauge Foreign=\"Collapsed\" />");
        var tokens = Classify(text, LazyGauge.Value);

        Assert.Equal(XamlTokenType.Property, TokenAt(text, tokens, "Foreign").Type);
        AssertNoTokenOver(text, tokens, "Collapsed");
    }

    [Fact]
    public void X_name_value_is_a_variable_declaration()
    {
        var text = Doc("  <TextBlock x:Name=\"Title\" />");

        var token = TokenAt(text, Restored(text), "Title");

        Assert.Equal(XamlTokenType.Variable, token.Type);
        Assert.Equal(XamlTokenModifier.Declaration, token.Modifiers);
    }

    [Fact]
    public void X_key_value_is_a_variable_declaration()
    {
        var text = Doc("  <TextBlock x:Key=\"Headline\" />");

        var token = TokenAt(text, Restored(text), "Headline");

        Assert.Equal(XamlTokenType.Variable, token.Type);
        Assert.Equal(XamlTokenModifier.Declaration, token.Modifiers);
    }

    [Fact]
    public void Static_resource_gets_a_macro_on_the_extension_and_a_variable_on_a_known_key()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource AccentBrush}\" />");
        var tokens = Restored(text);

        Assert.Equal(XamlTokenType.Macro, TokenAt(text, tokens, "StaticResource").Type);

        var key = TokenAt(text, tokens, "AccentBrush");
        Assert.Equal(XamlTokenType.Variable, key.Type);
        Assert.Equal(XamlTokenModifier.None, key.Modifiers);
    }

    [Fact]
    public void Static_resource_with_an_unknown_key_gets_only_the_macro()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource Nonesuch}\" />");
        var tokens = Restored(text);

        Assert.Equal(XamlTokenType.Macro, TokenAt(text, tokens, "StaticResource").Type);
        AssertNoTokenOver(text, tokens, "Nonesuch");
    }

    [Fact]
    public void Binding_member_names_and_paths_are_left_to_the_grammar()
    {
        var text = Doc("  <TextBlock Text=\"{Binding Greeting, Mode=OneWay}\" />");
        var tokens = Restored(text);

        Assert.Equal(XamlTokenType.Macro, TokenAt(text, tokens, "Binding").Type);
        AssertNoTokenOver(text, tokens, "Greeting");
        AssertNoTokenOver(text, tokens, "Mode");
        AssertNoTokenOver(text, tokens, "OneWay");
    }

    [Fact]
    public void Nested_markup_extensions_are_each_a_macro()
    {
        var text = Doc("  <TextBlock Tag=\"{Binding Source={StaticResource AccentBrush}, Path=Main}\" />");
        var tokens = Restored(text);

        Assert.Equal(XamlTokenType.Macro, TokenAt(text, tokens, "Binding").Type);
        Assert.Equal(XamlTokenType.Macro, TokenAt(text, tokens, "StaticResource").Type);
        Assert.Equal(XamlTokenType.Variable, TokenAt(text, tokens, "AccentBrush").Type);
    }

    [Fact]
    public void An_x_prefixed_markup_extension_name_is_a_macro_including_its_prefix()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Greeting}\" />");

        Assert.Equal(XamlTokenType.Macro, TokenAt(text, Restored(text), "x:Bind").Type);
    }

    // ---- Rule 5 and the degradation ladder ---------------------------------------------------

    [Fact]
    public void Degraded_project_still_classifies_source_types_but_not_catalog_types()
    {
        var text = Doc("  <controls:Badge Label=\"new\" />\n  <TextBlock Text=\"hi\" />");
        var tokens = Classify(text, LazyDegraded.Value);

        var badge = TokenAt(text, tokens, "Badge");
        Assert.Equal(XamlTokenType.Class, badge.Type);
        Assert.Equal(XamlTokenModifier.None, badge.Modifiers);
        Assert.Equal(XamlTokenType.Property, TokenAt(text, tokens, "Label").Type);

        // Nothing in the catalog-backed default set resolves without a restore.
        AssertNoTokenOver(text, tokens, "TextBlock");
    }

    [Fact]
    public void With_no_project_only_markup_extensions_and_name_declarations_are_classified()
    {
        var text = Doc(
            "  <TextBlock x:Name=\"Title\" Visibility=\"Collapsed\"\n" +
            "             Text=\"{StaticResource AccentBrush}\" />");
        var tokens = Classify(text, project: null);

        Assert.Equal(XamlTokenType.Macro, TokenAt(text, tokens, "StaticResource").Type);

        var name = TokenAt(text, tokens, "Title");
        Assert.Equal(XamlTokenType.Variable, name.Type);
        Assert.Equal(XamlTokenModifier.Declaration, name.Modifiers);

        // Nothing type-derived: no element class, no property, no enum member, and no resource
        // key (which needs the project's XAML index to be confirmed).
        Assert.All(tokens, t => Assert.True(
            t.Type == XamlTokenType.Macro ||
            (t.Type == XamlTokenType.Variable && t.Modifiers.HasFlag(XamlTokenModifier.Declaration)),
            $"unexpected {t.Type}/{t.Modifiers} token over '{TextOf(text, t)}' with no project"));
    }

    // ---- Invariants ---------------------------------------------------------------------------

    public static TheoryData<string> EveryFixtureDocument()
    {
        var data = new TheoryData<string>();
        foreach (var text in FixtureDocuments())
        {
            data.Add(text);
        }

        return data;
    }

    private static IEnumerable<string> FixtureDocuments()
    {
        yield return Doc("  <TextBlock />");
        yield return Doc("  <controls:Badge Label=\"new\" />");
        yield return Doc("  <TextBlock Grid.Row=\"0\" Visibility=\"Collapsed\" x:Name=\"Title\" />");
        yield return Doc("  <Grid>\n    <Grid.RowDefinitions />\n    <TextBlock Text=\"{Binding Source={StaticResource AccentBrush}, Path=Main}\" />\n  </Grid>");
        yield return Doc("  <!-- a comment --><TextBlock><![CDATA[<Grid Text=\"x\" />]]></TextBlock>");
        yield return Doc("  <android:TextBlock android:Visibility=\"Collapsed\" />");

        foreach (var file in MiniprojectFixture.FixtureFiles("*.xaml"))
        {
            yield return File.ReadAllText(file);
        }

        var grammar = Path.Combine(AppContext.BaseDirectory, "fixtures", "grammar");
        if (Directory.Exists(grammar))
        {
            foreach (var file in Directory.EnumerateFiles(grammar, "*.xaml"))
            {
                yield return File.ReadAllText(file);
            }
        }
    }

    [Theory]
    [MemberData(nameof(EveryFixtureDocument))]
    public void Tokens_are_sorted_by_start_and_never_overlap(string text)
    {
        foreach (var project in new[] { LazyRestored.Value, LazyDegraded.Value, null })
        {
            var tokens = Classify(text, project);
            int previousEnd = 0;

            foreach (var token in tokens)
            {
                Assert.True(token.Span.Length > 0, "a zero-length token was emitted");
                Assert.True(token.Span.Start >= previousEnd,
                    $"token over '{TextOf(text, token)}' at {token.Span.Start} overlaps or precedes the previous one ending at {previousEnd}");
                Assert.True(token.Span.Start + token.Span.Length <= text.Length, "a token ran past the end of the document");
                previousEnd = token.Span.Start + token.Span.Length;
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<")]
    [InlineData("<Page")]
    [InlineData("</Page>")]
    [InlineData("<Page><Grid Text=")]
    [InlineData("<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><TextBlock Text=\"{Binding\" /></Page>")]
    [InlineData("<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><Grid. /><.Row /><a:b: /></Page>")]
    [InlineData("<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><TextBlock Text=\"{{{{{{{{\" x:Name= /></Page>")]
    [InlineData("<!-- unterminated comment")]
    [InlineData("<![CDATA[ <Grid /> ")]
    [InlineData("<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><TextBlock Visibility=\"Coll\napsed\" /></Page>")]
    public void Classification_never_throws_on_malformed_markup(string text)
    {
        foreach (var project in new[] { LazyRestored.Value, LazyDegraded.Value, null })
        {
            var tokens = Classify(text, project);
            Assert.NotNull(tokens);
            Assert.All(tokens, t => Assert.True(
                t.Span.Start >= 0 && t.Span.Start + t.Span.Length <= text.Length,
                "a token escaped the document bounds"));
        }
    }

    // ---- The resource-key site (SemanticTokenClassifier.cs ~452) switched from
    // _project.Xaml.Resources to _project.VisibleXaml. Exercised against the App+Lib fixture
    // (MultiprojectFixture) - see CompletionEngineTests' own multi-project region for why this has
    // to go through the real WorkspaceIndexer rather than a hand-built ProjectContext.
    //
    // The element-Class-token site needed no edit at all - it already rides on
    // ProjectContext.ResolveXmlNamespace, which searches VisibleSources - so this
    // first test is a regression guard confirming that ride-along still holds, not a change this
    // task made.

    private static string AppMainPageDoc(string body) =>
        "<Page x:Class=\"Multi.App.MainPage\"\n" +
        "      xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:lib=\"using:Multi.Lib.Controls\">\n" +
        body + "\n</Page>";

    [Fact]
    public async Task A_referenced_projects_control_element_is_a_class_without_the_default_library_modifier()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text = AppMainPageDoc("  <lib:Gauge />");

        var tokens = Classify(text, appProject);
        var token = TokenAt(text, tokens, "Gauge");

        Assert.Equal(XamlTokenType.Class, token.Type);
        Assert.Equal(XamlTokenModifier.None, token.Modifiers);
    }

    [Fact]
    public async Task A_referenced_projects_resource_key_is_classified_as_a_known_variable()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text = AppMainPageDoc("  <TextBlock Text=\"{StaticResource LibBrush}\" />");

        var tokens = Classify(text, appProject);
        var key = TokenAt(text, tokens, "LibBrush");

        Assert.Equal(XamlTokenType.Variable, key.Type);
        Assert.Equal(XamlTokenModifier.None, key.Modifiers);
    }
}
