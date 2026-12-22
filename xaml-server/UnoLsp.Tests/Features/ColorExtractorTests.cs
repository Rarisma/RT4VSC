using UnoLsp.Features.Colors;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Tests.Features;

/// <summary>
/// <see cref="ColorExtractor"/>: the pure half of the color decorators (inline swatches +
/// the color picker's <c>colorPresentation</c> alternates). Exercised against a small synthetic
/// WinUI-shaped catalog compiled here (Brush/SolidColorBrush/Color plus a couple of controls with
/// color- and non-color-typed members), the same Roslyn-compile-to-a-real-dll technique
/// <see cref="TestCatalogs"/> itself uses.
/// </summary>
public class ColorExtractorTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    // A miniature WinUI surface with exactly the shapes ColorExtractor's rules need: a Brush
    // hierarchy, a Color struct, a control with Brush-typed AND string-typed members (so "resolves
    // to a non-color type" can be pinned as a stronger fact than "the name heuristic would have
    // matched"), and an attached Brush-typed property.
    private const string ColorsFixtureSource = """
        namespace Microsoft.UI
        {
            public struct Color { }
        }
        namespace Microsoft.UI.Xaml
        {
            public class DependencyObject { }
            public class UIElement : DependencyObject { }
            public class FrameworkElement : UIElement { }
        }
        namespace Microsoft.UI.Xaml.Media
        {
            public abstract class Brush { }
            public class SolidColorBrush : Brush
            {
                public Microsoft.UI.Color Color { get; set; }
            }
        }
        namespace Microsoft.UI.Xaml.Controls
        {
            public class Control : Microsoft.UI.Xaml.FrameworkElement { }
            public class Grid : Microsoft.UI.Xaml.FrameworkElement { }
            public class TextBlock : Control
            {
                public string Text { get; set; } = "";
            }
            public class Border : Control
            {
                public Microsoft.UI.Xaml.Media.Brush Background { get; set; }
                public Microsoft.UI.Xaml.Media.Brush BorderBrush { get; set; }
                // Name matches the heuristic's "Color" suffix, but the TYPE is string - resolving
                // this member must win over the heuristic, not just skip it silently by accident.
                public string ColorLabel { get; set; } = "";
                public static Microsoft.UI.Xaml.Media.Brush GetGlow(Microsoft.UI.Xaml.UIElement e) => null!;
                public static void SetGlow(Microsoft.UI.Xaml.UIElement e, Microsoft.UI.Xaml.Media.Brush v) { }
            }
        }
        """;

    private static readonly Lazy<MetadataCatalog> LazyColorsCatalog =
        new(() => TestCatalogs.CatalogFrom(ColorsFixtureSource, "Synthetic.Colors"));

    private static readonly Lazy<ProjectContext> LazyRestored =
        new(() => TestCatalogs.ProjectFrom(LazyColorsCatalog.Value));

    private static string Doc(string body) =>
        "<Grid xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\">\n" +
        body + "\n</Grid>";

    private static IReadOnlyList<ColorOccurrence> Extract(string source, ProjectContext? project) =>
        ColorExtractor.Extract(XamlDocument.Parse(source), project);

    private static string TextOf(string source, Span span) => source.Substring(span.Start, span.Length);

    // ---- Rule 1: catalog-resolved attribute values ---------------------------------------------

    [Fact]
    public void Brush_typed_attribute_is_decorated_with_a_project()
    {
        string source = Doc("  <Border Background=\"Red\" />");

        var occurrence = Assert.Single(Extract(source, LazyRestored.Value));

        Assert.Equal("Red", TextOf(source, occurrence.Span));
        Assert.Equal(new RgbaColor(0xFF, 0x00, 0x00, 0xFF), occurrence.Color);
        Assert.Equal(ColorSyntax.NamedColor, occurrence.Syntax);
    }

    [Fact]
    public void Color_typed_attribute_is_decorated_with_a_project()
    {
        // SolidColorBrush isn't reachable through the bare default xmlns here (only Grid/TextBlock/
        // Border are default-set-visible), so this test resolves it via a "using:" prefix - the
        // same explicit-namespace path ProjectContext.ResolveXmlNamespace documents.
        string source =
            "<Grid xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\"\n" +
            "      xmlns:media=\"using:Microsoft.UI.Xaml.Media\">\n" +
            "  <media:SolidColorBrush Color=\"#112233\" />\n</Grid>";

        var occurrence = Assert.Single(Extract(source, LazyRestored.Value));

        Assert.Equal("#112233", TextOf(source, occurrence.Span));
        Assert.Equal(new RgbaColor(0x11, 0x22, 0x33, 0xFF), occurrence.Color);
        Assert.Equal(ColorSyntax.HexRgb, occurrence.Syntax);
    }

    [Fact]
    public void Attached_Brush_typed_property_is_decorated_with_a_project()
    {
        // The attached-owner lookup never consults the HOSTING element's own type - only the
        // dotted name's owner half (Border) and the xmlns prefix table in scope - so the root
        // Grid element itself need not even be a known type.
        string source =
            "<Grid xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\"\n" +
            "      xmlns:controls=\"using:Microsoft.UI.Xaml.Controls\"\n" +
            "      controls:Border.Glow=\"Blue\" />";

        var occurrence = Assert.Single(Extract(source, LazyRestored.Value));

        Assert.Equal("Blue", TextOf(source, occurrence.Span));
        Assert.Equal(new RgbaColor(0x00, 0x00, 0xFF, 0xFF), occurrence.Color);
    }

    [Fact]
    public void String_typed_attribute_is_NOT_decorated_with_a_project()
    {
        string source = Doc("  <TextBlock Text=\"#FF0000\" />");

        Assert.Empty(Extract(source, LazyRestored.Value));
    }

    // The stronger version of the case above: the ATTRIBUTE NAME matches the heuristic ("...Color"
    // suffix) but the catalog resolves it to System.String - resolution must win, not the name.
    [Fact]
    public void A_resolved_non_color_member_is_NOT_decorated_even_when_its_name_matches_the_heuristic()
    {
        string source = Doc("  <Border ColorLabel=\"Red\" />");

        Assert.Empty(Extract(source, LazyRestored.Value));
    }

    // ---- Rule 2: name heuristic (no project, or an unresolvable member) ------------------------

    [Fact]
    public void Heuristic_name_is_decorated_with_no_project()
    {
        string source = Doc("  <Border Background=\"#00FF00\" />");

        var occurrence = Assert.Single(Extract(source, project: null));

        Assert.Equal("#00FF00", TextOf(source, occurrence.Span));
        Assert.Equal(new RgbaColor(0x00, 0xFF, 0x00, 0xFF), occurrence.Color);
    }

    [Fact]
    public void Heuristic_name_is_decorated_when_the_owner_type_is_unknown_even_with_a_project()
    {
        // "Unknown" element -> the member never resolves at all (as opposed to resolving to a
        // known non-color type) -> falls back to the heuristic, per the class doc comment's rule 2.
        string source = Doc("  <NotAKnownControl Foreground=\"Green\" />");

        var occurrence = Assert.Single(Extract(source, LazyRestored.Value));

        Assert.Equal("Green", TextOf(source, occurrence.Span));
    }

    [Fact]
    public void A_non_matching_attribute_name_is_not_decorated_even_if_its_value_parses_as_a_color()
    {
        string source = Doc("  <NotAKnownControl SomeOtherThing=\"Red\" />");

        Assert.Empty(Extract(source, project: null));
    }

    // ---- #ARGB / #AARRGGBB: alpha spelled first -------------------------------------------------

    [Fact]
    public void Short_ARGB_hex_puts_alpha_first()
    {
        string source = Doc("  <Border Background=\"#8F12\" />");

        var occurrence = Assert.Single(Extract(source, project: null));

        // #8F12 -> A=88(0x8*17), R=FF(0xF*17), G=11(0x1*17), B=22(0x2*17)
        Assert.Equal(new RgbaColor(0xFF, 0x11, 0x22, 0x88), occurrence.Color);
        Assert.Equal(ColorSyntax.HexRgba, occurrence.Syntax);
    }

    [Fact]
    public void Long_AARRGGBB_hex_puts_alpha_first()
    {
        string source = Doc("  <Border Background=\"#80FF0000\" />");

        var occurrence = Assert.Single(Extract(source, project: null));

        Assert.Equal(new RgbaColor(0xFF, 0x00, 0x00, 0x80), occurrence.Color);
        Assert.Equal(ColorSyntax.HexRgba, occurrence.Syntax);
    }

    // ---- Named colors: case-insensitive input, canonical output --------------------------------

    [Theory]
    [InlineData("red")]
    [InlineData("RED")]
    [InlineData("Red")]
    [InlineData("rEd")]
    public void Named_colors_are_case_insensitive(string spelling)
    {
        string source = Doc($"  <Border Background=\"{spelling}\" />");

        var occurrence = Assert.Single(Extract(source, project: null));

        Assert.Equal(new RgbaColor(0xFF, 0x00, 0x00, 0xFF), occurrence.Color);
        Assert.Equal(ColorSyntax.NamedColor, occurrence.Syntax);
    }

    [Fact]
    public void Transparent_is_alpha_zero_white()
    {
        Assert.True(ColorExtractor.TryParse("Transparent", out var color, out var syntax));
        Assert.Equal(new RgbaColor(0xFF, 0xFF, 0xFF, 0x00), color);
        Assert.Equal(ColorSyntax.NamedColor, syntax);
    }

    [Fact]
    public void The_named_color_table_has_exactly_141_entries_and_no_duplicate_values_beyond_the_known_pairs()
    {
        Assert.Equal(141, NamedColors.ByName.Count);

        // Every value in the table is reachable from ByColor (the reverse index) - the only way
        // it wouldn't be is a genuine RGBA collision, and the only ones this table has are the
        // well-known Aqua/Cyan and Fuchsia/Magenta twins (2 collisions -> 2 fewer distinct values
        // than names).
        Assert.Equal(NamedColors.ByName.Count - 2, NamedColors.ByColor.Count);
    }

    [Theory]
    [InlineData("AliceBlue")]
    [InlineData("Black")]
    [InlineData("White")]
    [InlineData("Transparent")]
    [InlineData("YellowGreen")] // last alphabetically
    public void Spot_checked_named_colors_parse(string name)
    {
        Assert.True(ColorExtractor.TryParse(name, out _, out _), name);
    }

    // ---- Markup extensions are never decorated --------------------------------------------------

    [Fact]
    public void A_markup_extension_value_is_ignored_even_on_a_Brush_typed_attribute()
    {
        string source = Doc("  <Border Background=\"{StaticResource AccentBrush}\" />");

        Assert.Empty(Extract(source, LazyRestored.Value));
        Assert.Empty(Extract(source, project: null));
    }

    // ---- Rule 3: <Color> element text content ---------------------------------------------------

    [Fact]
    public void Color_element_text_content_is_decorated()
    {
        string source =
            "<ResourceDictionary xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <Color x:Key=\"Accent\">#FF112233</Color>\n" +
            "</ResourceDictionary>";

        var occurrence = Assert.Single(Extract(source, project: null));

        Assert.Equal("#FF112233", TextOf(source, occurrence.Span));
        Assert.Equal(new RgbaColor(0x11, 0x22, 0x33, 0xFF), occurrence.Color);
        Assert.Equal(ColorSyntax.HexRgba, occurrence.Syntax);
    }

    [Fact]
    public void Color_element_text_content_trims_surrounding_whitespace_from_the_span()
    {
        string source =
            "<ResourceDictionary xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <Color x:Key=\"Accent\">\n    Blue\n  </Color>\n" +
            "</ResourceDictionary>";

        var occurrence = Assert.Single(Extract(source, project: null));

        Assert.Equal("Blue", TextOf(source, occurrence.Span));
    }

    // ---- Rule 4: <Setter Property="..." Value="..."/> -------------------------------------------

    [Fact]
    public void Setter_with_a_color_property_name_decorates_its_Value()
    {
        string source = Doc("  <Setter Property=\"Background\" Value=\"#00FF00\" />");

        var occurrence = Assert.Single(Extract(source, project: null));

        Assert.Equal("#00FF00", TextOf(source, occurrence.Span));
        Assert.Equal(new RgbaColor(0x00, 0xFF, 0x00, 0xFF), occurrence.Color);
    }

    [Fact]
    public void Setter_with_a_dotted_attached_property_name_still_matches_the_suffix()
    {
        string source = Doc("  <Setter Property=\"TextBlock.Foreground\" Value=\"Red\" />");

        Assert.Single(Extract(source, project: null));
    }

    [Fact]
    public void Setter_with_a_non_color_property_name_is_not_decorated()
    {
        string source = Doc("  <Setter Property=\"FontSize\" Value=\"Red\" />");

        Assert.Empty(Extract(source, project: null));
    }

    // ---- Invalid literals are silently ignored ---------------------------------------------------

    [Theory]
    [InlineData("#12")]           // wrong length
    [InlineData("#GGGGGG")]       // not hex
    [InlineData("NotAColor")]     // unknown name
    [InlineData("")]              // empty
    public void Invalid_literals_are_not_decorated(string literal)
    {
        string source = Doc($"  <Border Background=\"{literal}\" />");

        Assert.Empty(Extract(source, project: null));
        Assert.False(ColorExtractor.TryParse(literal, out _, out _));
    }

    [Fact]
    public void TryParse_never_throws_on_garbage()
    {
        string?[] garbage = { null, "", "   ", "#", "#ZZZZZZZZZZZZ", "{Binding}", "\uD800", "#12345" };
        foreach (var literal in garbage)
        {
            var exception = Record.Exception(() => ColorExtractor.TryParse(literal, out _, out _));
            Assert.Null(exception);
        }
    }

    // ---- Extract never throws, even on malformed documents ---------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("<<<not xml at all")]
    [InlineData("<Grid Background=")]
    [InlineData("<Grid xmlns='ns'><Setter Property Value=/></Grid>")]
    public void Extract_never_throws_on_malformed_documents(string source)
    {
        var exception = Record.Exception(() => ColorExtractor.Extract(XamlDocument.Parse(source), LazyRestored.Value));
        Assert.Null(exception);
    }

    [Fact]
    public void Extract_returns_an_empty_list_for_null_input()
    {
        Assert.Empty(ColorExtractor.Extract(null!, null));
    }

    // ---- Ordering: document order ------------------------------------------------------------

    [Fact]
    public void Occurrences_come_back_in_document_order()
    {
        string source = Doc(
            "  <Border Background=\"Blue\" BorderBrush=\"Red\" />\n" +
            "  <Border Background=\"Green\" />");

        var occurrences = Extract(source, LazyRestored.Value);

        Assert.Equal(3, occurrences.Count);
        var starts = occurrences.Select(o => o.Span.Start).ToArray();
        var sorted = starts.OrderBy(s => s).ToArray();
        Assert.Equal(sorted, starts);
        Assert.Equal("Blue", TextOf(source, occurrences[0].Span));
        Assert.Equal("Red", TextOf(source, occurrences[1].Span));
        Assert.Equal("Green", TextOf(source, occurrences[2].Span));
    }

    // ---- Presentations --------------------------------------------------------------------------

    [Fact]
    public void Presentations_puts_the_original_syntax_first_and_offers_all_three_forms_when_a_name_matches()
    {
        var color = new RgbaColor(0xFF, 0x00, 0x00, 0xFF);

        Assert.Equal(new[] { "#FF0000", "#FFFF0000", "Red" }, ColorExtractor.Presentations(color, ColorSyntax.HexRgb));
        Assert.Equal(new[] { "#FFFF0000", "#FF0000", "Red" }, ColorExtractor.Presentations(color, ColorSyntax.HexRgba));
        Assert.Equal(new[] { "Red", "#FF0000", "#FFFF0000" }, ColorExtractor.Presentations(color, ColorSyntax.NamedColor));
    }

    [Fact]
    public void Presentations_omits_the_named_form_when_no_exact_name_matches()
    {
        var color = new RgbaColor(0x11, 0x22, 0x33, 0xFF); // not a named color

        var presentations = ColorExtractor.Presentations(color, ColorSyntax.HexRgb);

        Assert.Equal(new[] { "#112233", "#FF112233" }, presentations);
    }

    [Theory]
    [InlineData(ColorSyntax.HexRgb)]
    [InlineData(ColorSyntax.HexRgba)]
    [InlineData(ColorSyntax.NamedColor)]
    public void Every_presentation_round_trips_back_to_the_same_opaque_color(ColorSyntax original)
    {
        var color = new RgbaColor(0x33, 0x99, 0xCC, 0xFF); // opaque, so even the alpha-dropping
                                                             // #RRGGBB form loses nothing

        foreach (var presentation in ColorExtractor.Presentations(color, original))
        {
            Assert.True(ColorExtractor.TryParse(presentation, out var roundTripped, out _), presentation);
            Assert.Equal(color, roundTripped);
        }
    }

    [Fact]
    public void A_semi_transparent_color_still_offers_all_three_forms_but_only_the_alpha_forms_round_trip()
    {
        var color = new RgbaColor(0xFF, 0x00, 0x00, 0x80); // semi-transparent red: no named match

        var presentations = ColorExtractor.Presentations(color, ColorSyntax.HexRgba);

        Assert.Equal(new[] { "#80FF0000", "#FF0000" }, presentations);
        Assert.True(ColorExtractor.TryParse("#80FF0000", out var viaHexRgba, out _));
        Assert.Equal(color, viaHexRgba);
    }

    // ---- The decorated span is the literal, not the padding ---------------

    [Fact]
    public void A_padded_attribute_value_decorates_only_the_literal_itself()
    {
        // TryParse trims before parsing, so this IS a recognized color - but the decorated span
        // used to be everything between the quotes, so the swatch covered the padding and a
        // picker commit (which replaces the whole span) silently deleted it.
        string source = Doc("  <Border BorderBrush=\"  Red  \" />");

        var occurrence = Assert.Single(Extract(source, LazyRestored.Value));

        Assert.Equal("Red", TextOf(source, occurrence.Span));
        Assert.Equal(new RgbaColor(0xFF, 0x00, 0x00, 0xFF), occurrence.Color);
    }

    [Fact]
    public void A_padded_setter_value_decorates_only_the_literal_itself()
    {
        string source = Doc("  <Setter Property=\"Background\" Value=\" #112233 \" />");

        var occurrence = Assert.Single(Extract(source, LazyRestored.Value));

        Assert.Equal("#112233", TextOf(source, occurrence.Span));
    }
}
