using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Language.Xml;
using UnoLsp.Features.Formatting;
using UnoLsp.Parsing;
using UnoLsp.Tests.Metadata;

namespace UnoLsp.Tests.Features;

public class XamlFormatterTests
{
    private static readonly FormatOptions Default = new();

    // test/grammar/*.xaml lives outside this project's own tree, so UnoLsp.Tests.csproj pulls
    // the three fixture files in under a Link (mirroring how fixtures/miniproject is copied) so
    // they land here at run time. See the csproj comment next to that Content item for details.
    private static readonly string GrammarFixtureRoot =
        Path.Combine(AppContext.BaseDirectory, "fixtures", "grammar");

    // --- Rule 1: normalized indentation - children one level deeper than parent. ---

    [Fact]
    public void Rule1_Children_indented_one_level_deeper_than_parent()
    {
        string input = "<Page><Grid><TextBlock Text=\"hi\" /></Grid></Page>";

        string expected =
            "<Page>\n" +
            "    <Grid>\n" +
            "        <TextBlock Text=\"hi\" />\n" +
            "    </Grid>\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.Format(input, Default));
    }

    // --- Rule 2: over-threshold attributes each get their own line, aligned under the first. ---

    [Fact]
    public void Rule2_Attributes_over_threshold_go_one_per_line_aligned_under_first()
    {
        string input = "<Grid A=\"1\" B=\"2\" C=\"3\" D=\"4\" />"; // 4 attrs > default threshold (3)
        string pad = new string(' ', "<Grid".Length + 1);

        string expected =
            "<Grid A=\"1\"\n" +
            pad + "B=\"2\"\n" +
            pad + "C=\"3\"\n" +
            pad + "D=\"4\" />\n";

        Assert.Equal(expected, XamlFormatter.Format(input, Default));
    }

    [Fact]
    public void Rule2_Attributes_at_or_under_threshold_stay_on_one_line()
    {
        string input = "<Grid A=\"1\" B=\"2\" C=\"3\" />"; // exactly the default threshold (3)

        Assert.Equal("<Grid A=\"1\" B=\"2\" C=\"3\" />\n", XamlFormatter.Format(input, Default));
    }

    // --- Rule 3: root xmlns block is always one-per-line, ordered xmlns/xmlns:x/alphabetical. ---

    [Fact]
    public void Rule3_Root_xmlns_always_one_per_line_ordered_before_other_attributes()
    {
        string input =
            "<Page x:Class=\"MyApp.MainPage\" " +
            "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
            "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" +
            "<Grid /></Page>";

        string pad = new string(' ', "<Page".Length + 1);

        string expected =
            "<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"\n" +
            pad + "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"\n" +
            pad + "x:Class=\"MyApp.MainPage\">\n" +
            "    <Grid />\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.Format(input, Default));
    }

    [Fact]
    public void Rule3_Root_xmlns_still_one_per_line_even_under_the_threshold()
    {
        // Two xmlns attributes, nothing else - "at or under threshold" would normally mean
        // single-line under rule 2, but rule 3 overrides that for root xmlns unconditionally.
        string input =
            "<Page xmlns=\"urn:a\" xmlns:x=\"urn:b\"><Grid /></Page>";
        string pad = new string(' ', "<Page".Length + 1);

        string expected =
            "<Page xmlns=\"urn:a\"\n" +
            pad + "xmlns:x=\"urn:b\">\n" +
            "    <Grid />\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.Format(input, Default));
    }

    // --- Rule 4: attribute order groups (x:Key/... ; Grid.*/Canvas.* ; sizing ; alphabetical). ---

    [Fact]
    public void Rule4_Attributes_ordered_into_groups_when_OrderAttributes_is_true()
    {
        string input =
            "<Page xmlns=\"urn:a\"><Button VerticalAlignment=\"Center\" Grid.Row=\"1\" " +
            "Width=\"10\" x:Name=\"Btn\" Height=\"5\" Grid.Column=\"2\" Margin=\"1\" " +
            "Foo=\"bar\" x:Key=\"k\" /></Page>";

        string output = XamlFormatter.Format(input, Default);

        // Expected order: group 1 (x:Key, x:Name) - group 2 (Grid.Row, Grid.Column) -
        // group 3 (Width, Height, Margin, VerticalAlignment) - group 4 (Foo).
        string[] expectedOrder =
        {
            "x:Key", "x:Name", "Grid.Row", "Grid.Column", "Width", "Height", "Margin",
            "VerticalAlignment", "Foo",
        };

        int previousIndex = -1;
        foreach (string name in expectedOrder)
        {
            int index = output.IndexOf(name + "=", StringComparison.Ordinal);
            Assert.True(index > previousIndex, $"expected '{name}' to appear after the previous attribute");
            previousIndex = index;
        }
    }

    // X:Class leads group 1. Before the fix it was in no group at all, so it fell
    // into group 4 and a scaffolded page came back with x:Class sorted BELOW x:Name.
    [Fact]
    public void Rule4_x_Class_leads_group_1_ahead_of_x_Key_x_Uid_and_x_Name()
    {
        string input =
            "<Page xmlns=\"urn:a\" Foo=\"bar\" x:Name=\"Root\" x:Uid=\"u\" x:Key=\"k\" " +
            "x:Class=\"MyApp.MainPage\"><Grid /></Page>";

        string output = XamlFormatter.Format(input, Default);

        string[] expectedOrder = { "xmlns=", "x:Class=", "x:Key=", "x:Uid=", "x:Name=", "Foo=" };

        int previousIndex = -1;
        foreach (string name in expectedOrder)
        {
            int index = output.IndexOf(name, StringComparison.Ordinal);
            Assert.True(index > previousIndex, $"expected '{name}' to appear after the previous attribute");
            previousIndex = index;
        }
    }

    [Fact]
    public void Rule4_Attributes_left_in_original_order_when_OrderAttributes_is_false()
    {
        var options = Default with { OrderAttributes = false };
        string input = "<Page xmlns=\"urn:a\"><Button Foo=\"bar\" Width=\"10\" x:Key=\"k\" /></Page>";

        string output = XamlFormatter.Format(input, options);

        int foo = output.IndexOf("Foo=", StringComparison.Ordinal);
        int width = output.IndexOf("Width=", StringComparison.Ordinal);
        int key = output.IndexOf("x:Key=", StringComparison.Ordinal);
        Assert.True(foo < width && width < key, "original attribute order should be preserved");
    }

    // --- Rule 5: attribute values byte-identical; comments/CDATA emitted verbatim in place. ---

    [Fact]
    public void Rule5_Attribute_values_byte_identical_and_comments_CDATA_verbatim()
    {
        string input =
            "<Page xmlns=\"urn:a\"><!-- keep me --><TextBlock Text=\"Hello &amp; 'World'  \" />" +
            "<![CDATA[raw <data> & stuff]]></Page>";

        string output = XamlFormatter.Format(input, Default);

        Assert.Contains("Text=\"Hello &amp; 'World'  \"", output);
        Assert.Contains("<!-- keep me -->", output);
        Assert.Contains("<![CDATA[raw <data> & stuff]]>", output);
    }

    // --- Rule 6: blank lines between siblings collapsed to at most one. ---

    [Fact]
    public void Rule6_Blank_lines_between_siblings_collapsed_to_at_most_one()
    {
        string input = "<Page>\n  <Grid />\n\n\n\n  <Button />\n</Page>";

        string output = XamlFormatter.Format(input, Default);

        int gridEnd = output.IndexOf("<Grid />", StringComparison.Ordinal) + "<Grid />".Length;
        int buttonStart = output.IndexOf("<Button", StringComparison.Ordinal);
        string between = output[gridEnd..buttonStart];

        // Exactly one blank line = exactly two newlines (end of the Grid line, then the blank
        // line itself) before the Button line's indentation begins.
        Assert.Equal(2, between.Count(c => c == '\n'));
    }

    // --- Rule 7: a document with UNO0001 errors is returned unchanged. ---

    [Fact]
    public void Rule7_Malformed_document_with_UNO0001_returned_unchanged()
    {
        string input = "<Page><Grid></Page>"; // Grid never closed - mismatched end tag -> UNO0001

        Assert.Equal(input, XamlFormatter.Format(input, Default));
    }

    // --- Rule 8: self-closing form preserved as authored (and never collapsed the other way). ---

    [Fact]
    public void Rule8_Self_closing_preserved_and_spacing_normalized_to_one_space()
    {
        string input = "<Page><Grid/></Page>"; // no space before "/>"

        string output = XamlFormatter.Format(input, Default);

        Assert.Contains("<Grid />", output);
    }

    [Fact]
    public void Rule8_Paired_empty_element_stays_a_pair_not_collapsed_to_self_closing()
    {
        string input = "<Page><Grid></Grid></Page>";

        string output = XamlFormatter.Format(input, Default);

        Assert.Contains("<Grid></Grid>", output);
        Assert.DoesNotContain("<Grid />", output);
    }

    // --- Rule 9: idempotency - Format(Format(x)) == Format(x) for every fixture, plus a few
    // synthetic documents deliberately constructed to stress comments/CDATA/mixed content. ---

    public static IEnumerable<object[]> Fixtures()
    {
        foreach (string path in Directory.EnumerateFiles(GrammarFixtureRoot, "*.xaml"))
        {
            yield return new object[] { Path.GetFileName(path), File.ReadAllText(path) };
        }

        foreach (string path in MiniprojectFixture.FixtureFiles("*.xaml"))
        {
            yield return new object[] { Path.GetFileName(path), File.ReadAllText(path) };
        }

        yield return new object[]
        {
            "synthetic-comments-between-heavy-elements",
            "<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
            "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" +
            "<!-- header comment -->" +
            "<Grid A=\"1\" B=\"2\" C=\"3\" D=\"4\" x:Name=\"g\">" +
            "<!-- inner comment --><TextBlock Text=\"Hi\" /></Grid>" +
            "<!-- trailing comment -->" +
            "</Page>",
        };

        yield return new object[]
        {
            "synthetic-cdata",
            "<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
            "<TextBlock><![CDATA[raw <stuff> & things]]></TextBlock>" +
            "</Page>",
        };

        yield return new object[]
        {
            "synthetic-mixed-content",
            "<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">\n" +
            "  <TextBlock>\n" +
            "    Hello\n" +
            "    <Run Text=\"World\" />\n" +
            "    and more\n" +
            "  </TextBlock>\n" +
            "</Page>\n",
        };

        // The shape the original synthetic-mixed-content doc dodged - text glued
        // directly against inline tags with no whitespace at all ("Hello<Bold>", "</Bold>world")
        // alongside a newline embedded in the middle of a run ("world\nnext"), all in one element.
        yield return new object[]
        {
            "synthetic-glued-inline-content",
            "<Page xmlns=\"urn:a\"><TextBlock>Hello<Bold>hi</Bold>world\nnext</TextBlock></Page>",
        };

        // TextBlock.Inlines with only ELEMENT children (no text node anywhere in
        // TextBlock's own content list) - a spaced pair and a glued pair of Runs, side by side,
        // so the fixture exercises both "gap survives" and "no gap stays no gap" at once.
        yield return new object[]
        {
            "synthetic-whitespace-significant-element-siblings",
            "<Page xmlns=\"urn:a\"><TextBlock><Run>a</Run> <Run>b</Run><Run>c</Run></TextBlock></Page>",
        };
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Rule9_Format_is_idempotent(string name, string text)
    {
        string once = XamlFormatter.Format(text, Default);
        string twice = XamlFormatter.Format(once, Default);

        Assert.True(once == twice, $"'{name}' did not round-trip stably through Format().");
    }

    // --- Content-preservation invariant - collapsing every whitespace run in the
    // rendered text content down to a single space must yield the SAME sequence before and
    // after formatting, for every fixture/synthetic above. This is what catches "deleted" vs.
    // "collapsed" whitespace that a plain idempotency check (Rule9, above) cannot: a bug that
    // consistently destroys a join space still round-trips through Format() twice with the same
    // (wrong) result. ---

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Rule9_Rendered_text_content_is_preserved_modulo_whitespace_collapsing(string name, string text)
    {
        string formatted = XamlFormatter.Format(text, Default);

        Assert.True(
            CollapsedText(text) == CollapsedText(formatted),
            $"'{name}': rendered text content changed after formatting (expected " +
            $"'{CollapsedText(text)}', got '{CollapsedText(formatted)}').");
    }

    // Extracts every XmlText node's raw content across the whole document, in document order,
    // concatenates it, and collapses every whitespace run down to a single space (trimming the
    // ends) - i.e. "the sequence of rendered text characters a XAML consumer would see".
    // Purely-structural block-level whitespace is excluded by construction: a "pure element"
    // container (see XamlFormatter.ClassifyContent's doc comment) has no XmlText content nodes
    // at all, so only genuinely meaningful text ever contributes here.
    //
    // ALSO walks each node's own leading trivia when the container it's directly
    // in is whitespace-significant (TextBlock.Inlines and friends - a small INDEPENDENT copy of
    // XamlFormatter's own list, deliberately not shared, so a bug in the real
    // WhitespaceSignificantContainers set can't quietly make this invariant tautological). That
    // is where the gap between two ELEMENT siblings lives when there is no text node at all to
    // carry it (confirmed by inspection - see XamlFormatter.ClassifyContent) - without this, the
    // exact regression this guards against (a literal space between two Run siblings getting
    // silently replaced by block layout) could recur without this invariant ever catching it.
    private static readonly HashSet<string> WhitespaceSignificantContainers = new(StringComparer.Ordinal)
    {
        "TextBlock", "Span", "Bold", "Italic", "Underline", "Hyperlink", "Paragraph",
    };

    private static string CollapsedText(string xaml)
    {
        var doc = XamlDocument.Parse(xaml);
        var sb = new StringBuilder();
        if (doc.RootElement is { } root)
        {
            AppendText(xaml, root, sb);
        }

        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static void AppendText(string xaml, IXmlElementSyntax element, StringBuilder sb)
    {
        int colon = (element.Name ?? string.Empty).IndexOf(':');
        string localName = colon >= 0 ? element.Name![(colon + 1)..] : element.Name ?? string.Empty;
        bool significant = WhitespaceSignificantContainers.Contains(localName);

        foreach (var node in element.Content)
        {
            if (significant)
            {
                sb.Append(node.GetLeadingTrivia().ToFullString());
            }

            if (node is XmlTextSyntax text)
            {
                sb.Append(xaml, text.Span.Start, text.Span.Length);
            }
            else if (node is IXmlElementSyntax child)
            {
                AppendText(xaml, child, sb);
            }
        }
    }

    // --- A text run's leading/trailing whitespace must
    // collapse to a single join space between content items, never be deleted outright. ---

    [Fact]
    public void MixedContent_join_space_around_inline_element_survives_and_is_idempotent()
    {
        // Reviewer repro (a): a newline directly before "world" must not delete the join space
        // between "hi" and "world" - it must collapse to exactly one space instead.
        string input = "<Page xmlns=\"urn:a\"><TextBlock>Hello <Bold>hi</Bold>\nworld</TextBlock></Page>";

        string once = XamlFormatter.Format(input, Default);
        string twice = XamlFormatter.Format(once, Default);

        Assert.Equal(once, twice);
        Assert.Equal("Hello hi world", CollapsedText(input));
        Assert.Equal("Hello hi world", CollapsedText(once));
    }

    [Fact]
    public void MixedContent_second_pass_does_not_eat_join_spaces()
    {
        // Reviewer repro (b): both join spaces (before and after <Bold>) must survive a SECOND
        // formatting pass too, not just the first.
        string input = "<Page xmlns=\"urn:a\"><TextBlock>Hello <Bold>hi</Bold> world</TextBlock></Page>";

        string once = XamlFormatter.Format(input, Default);
        string twice = XamlFormatter.Format(once, Default);

        Assert.Equal(once, twice);
        Assert.Equal("Hello hi world", CollapsedText(once));
        Assert.Equal("Hello hi world", CollapsedText(twice));
    }

    // --- TextBlock.Inlines (Run/Span/Bold/Italic/Underline/
    // Hyperlink/Paragraph) is a WhitespaceSignificantCollection - literal whitespace between
    // DIRECT ELEMENT children (no text node needed to trigger it) is part of the rendered text
    // and must survive as a single space, never be replaced with block one-per-line layout. ---

    [Fact]
    public void WhitespaceSignificantContainer_run_sibling_space_survives_glued_stays_glued_and_is_idempotent()
    {
        string spaced = "<Page xmlns=\"urn:a\"><TextBlock><Run>a</Run> <Run>b</Run></TextBlock></Page>";
        string glued = "<Page xmlns=\"urn:a\"><TextBlock><Run>a</Run><Run>b</Run></TextBlock></Page>";

        string spacedOnce = XamlFormatter.Format(spaced, Default);
        string spacedTwice = XamlFormatter.Format(spacedOnce, Default);
        string gluedOnce = XamlFormatter.Format(glued, Default);
        string gluedTwice = XamlFormatter.Format(gluedOnce, Default);

        // The single space between the Runs must survive exactly, not become block layout...
        Assert.Contains("<Run>a</Run> <Run>b</Run>", spacedOnce);
        Assert.DoesNotContain("<Run>a</Run>\n", spacedOnce);
        // ...and a directly-glued pair must stay glued - no phantom gap introduced.
        Assert.Contains("<Run>a</Run><Run>b</Run>", gluedOnce);
        Assert.DoesNotContain("<Run>a</Run> <Run>b</Run>", gluedOnce);

        Assert.Equal(spacedOnce, spacedTwice);
        Assert.Equal(gluedOnce, gluedTwice);
    }

    [Fact]
    public void Normal_container_element_siblings_still_get_block_layout_not_inline()
    {
        // A space between two element siblings is only rendered-text-significant inside a
        // TextBlock.Inlines-family container - inside an ordinary element like Grid it is pure
        // formatting, and still collapses into standard one-item-per-line block layout exactly
        // as it always has.
        string input = "<Grid><TextBlock /> <TextBlock /></Grid>";

        string expected =
            "<Grid>\n" +
            "    <TextBlock />\n" +
            "    <TextBlock />\n" +
            "</Grid>\n";

        Assert.Equal(expected, XamlFormatter.Format(input, Default));
    }

    // --- CRLF: the document's dominant line ending is preserved in the output. ---

    [Fact]
    public void CRLF_documents_keep_CRLF_line_endings_in_the_output()
    {
        string input = "<Page>\r\n  <Grid />\r\n</Page>";

        string output = XamlFormatter.Format(input, Default);

        Assert.Contains("\r\n", output);
        Assert.DoesNotContain("\n", output.Replace("\r\n", string.Empty));
    }

    [Fact]
    public void CRLF_tie_between_CRLF_and_lone_LF_prefers_CRLF()
    {
        // Exactly one CRLF newline and one lone LF newline - a tie.
        // DetectNewLine now prefers CRLF on a tie (as long as at least one CRLF exists) instead
        // of defaulting to LF.
        string input = "<Page>\r\n  <Grid />\n</Page>";

        string output = XamlFormatter.Format(input, Default);

        Assert.Contains("\r\n", output);
        Assert.DoesNotContain("\n", output.Replace("\r\n", string.Empty));
    }

    // --- Never throws, even on garbage input. ---

    [Theory]
    [InlineData("")]
    [InlineData("not xaml at all {{{")]
    [InlineData("<<<>>>")]
    [InlineData("<Page")]
    [InlineData("</>")]
    [InlineData("   \t\t\n\n   ")]
    [InlineData("￿ binary-ish")]
    public void Format_never_throws_on_garbage_input(string input)
    {
        var exception = Record.Exception(() => XamlFormatter.Format(input, Default));
        Assert.Null(exception);
    }

    [Fact]
    public void Format_never_throws_on_null_input()
    {
        var exception = Record.Exception(() => XamlFormatter.Format(null!, Default));
        Assert.Null(exception);
        Assert.Equal(string.Empty, XamlFormatter.Format(null!, Default));
    }

    // ---------------------------------------------------------------------------------------
    // Element-granularity Format Selection.
    //
    // FormatRange no longer reformats the whole document and splices lines back in. It expands
    // the requested range to whole lines, picks the OUTERMOST elements whose ENTIRE span (start
    // tag through end tag / self-closing tag) lies inside it, and replaces exactly those spans
    // with their reprinted subtree. Everything else - the parent's other children, comments
    // between siblings, an untouched sibling's sloppy spacing, and each selected element's own
    // leading indentation - stays byte-identical to the input.
    //
    // Trailing-newline rule (pinned by the two "root span" tests below): a replacement is the
    // subtree text alone - no trailing newline, no leading indent of its own - so FormatRange
    // never adds or removes a line anywhere. Format(), by contrast, always ends the document
    // with exactly one newline. So for a root element starting at offset 0:
    //   Format(text) == FormatRange(text, rootSpan)              when the input ended in one newline
    //   Format(text) == FormatRange(text, rootSpan) + newline    when the input ended without one
    // ---------------------------------------------------------------------------------------

    [Fact]
    public void FormatRange_formats_only_the_selected_element_and_leaves_everything_else_byte_identical()
    {
        string input =
            "<Page>\n" +
            "  <!--   keep   me   -->\n" +
            "  <Grid><TextBlock Text=\"a\"/></Grid>\n" +
            "  <Button    Content=\"b\"    />\n" +
            "</Page>\n";

        int start = input.IndexOf("  <Grid", StringComparison.Ordinal);
        int end = input.IndexOf('\n', start);

        // Only the Grid line is fully covered: the comment above it, the sloppy Button below it
        // and the Page's own tags come back untouched, character for character.
        string expected =
            "<Page>\n" +
            "  <!--   keep   me   -->\n" +
            "  <Grid>\n" +
            "      <TextBlock Text=\"a\" />\n" +
            "  </Grid>\n" +
            "  <Button    Content=\"b\"    />\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.FormatRange(input, start, end, Default));
    }

    [Fact]
    public void FormatRange_picks_the_outermost_element_when_a_nested_pair_is_fully_covered()
    {
        string input =
            "<Page>\n" +
            "  <Grid>\n" +
            "        <StackPanel><TextBlock Text=\"a\"/></StackPanel>\n" +
            "  </Grid>\n" +
            "</Page>\n";

        int start = input.IndexOf("  <Grid>", StringComparison.Ordinal);
        int end = input.IndexOf("</Grid>", StringComparison.Ordinal) + "</Grid>".Length;

        // Grid and StackPanel are both fully inside the range; only the outermost (Grid) is
        // replaced, and reprinting its subtree is what re-indents the StackPanel from its
        // hand-typed column 8 to Grid's column + one indent unit.
        var edits = XamlFormatter.ComputeRangeEdits(input, start, end, Default);
        var edit = Assert.Single(edits);
        Assert.Equal(input.IndexOf("<Grid>", StringComparison.Ordinal), edit.Span.Start);

        string expected =
            "<Page>\n" +
            "  <Grid>\n" +
            "      <StackPanel>\n" +
            "          <TextBlock Text=\"a\" />\n" +
            "      </StackPanel>\n" +
            "  </Grid>\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.FormatRange(input, start, end, Default));
    }

    [Fact]
    public void FormatRange_is_a_no_op_when_the_range_covers_only_attributes()
    {
        string input =
            "<Page>\n" +
            "  <Grid Background=\"Red\"\n" +
            "        Width=\"100\">\n" +
            "    <TextBlock Text=\"a\"/>\n" +
            "  </Grid>\n" +
            "</Page>\n";

        int start = input.IndexOf("Background", StringComparison.Ordinal);
        int end = start + "Background=\"Red\"".Length;

        Assert.Empty(XamlFormatter.ComputeRangeEdits(input, start, end, Default));
        Assert.Equal(input, XamlFormatter.FormatRange(input, start, end, Default));
    }

    [Fact]
    public void FormatRange_is_a_no_op_when_the_range_covers_only_part_of_an_element()
    {
        string input =
            "<Page>\n" +
            "  <Grid>\n" +
            "    <TextBlock Text=\"a\"/>\n" +
            "  </Grid>\n" +
            "</Page>\n";

        // The Grid's start tag alone - its end tag is two lines further down, so no element is
        // complete inside the range and nothing is touched.
        int start = input.IndexOf("  <Grid>", StringComparison.Ordinal);
        int end = start + "  <Grid>".Length;

        Assert.Empty(XamlFormatter.ComputeRangeEdits(input, start, end, Default));
        Assert.Equal(input, XamlFormatter.FormatRange(input, start, end, Default));
    }

    [Fact]
    public void FormatRange_formats_every_sibling_element_fully_inside_the_range()
    {
        string input =
            "<Page>\n" +
            "  <Grid><TextBlock Text=\"a\"/></Grid>\n" +
            "  <Button    Content=\"b\"/>\n" +
            "  <TextBox   Text=\"c\"/>\n" +
            "</Page>\n";

        int start = input.IndexOf("  <Button", StringComparison.Ordinal);
        int end = input.IndexOf("</Page>", StringComparison.Ordinal); // column 0 of the last line

        var edits = XamlFormatter.ComputeRangeEdits(input, start, end, Default);
        Assert.Equal(2, edits.Count);

        string expected =
            "<Page>\n" +
            "  <Grid><TextBlock Text=\"a\"/></Grid>\n" +
            "  <Button Content=\"b\" />\n" +
            "  <TextBox Text=\"c\" />\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.FormatRange(input, start, end, Default));
    }

    [Fact]
    public void FormatRange_expands_a_partial_line_selection_out_to_whole_lines()
    {
        // Two characters in the middle of the Grid's start tag. Both ends of the range expand -
        // back to the start of the line, forward to the end of it - so the Grid ends up fully
        // covered and gets formatted, which is what makes "click inside an element, hit Format
        // Selection" do the obvious thing.
        string input = "<Page>\n  <Grid><TextBlock Text=\"a\"/></Grid>\n</Page>\n";

        int start = input.IndexOf("Grid>", StringComparison.Ordinal);

        string expected =
            "<Page>\n" +
            "  <Grid>\n" +
            "      <TextBlock Text=\"a\" />\n" +
            "  </Grid>\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.FormatRange(input, start, start + 2, Default));
    }

    [Fact]
    public void FormatRange_treats_an_end_at_column_zero_as_excluding_that_line()
    {
        // "Up to but not including line 2" is how an editor spells a whole-line selection, so an
        // end already sitting at column 0 must NOT be expanded forward - doing so would format
        // an element the user never selected.
        string input =
            "<Page>\n" +
            "  <Button    Content=\"b\"/>\n" +
            "  <TextBox   Text=\"c\"/>\n" +
            "</Page>\n";

        int start = input.IndexOf("  <Button", StringComparison.Ordinal);
        int end = input.IndexOf("  <TextBox", StringComparison.Ordinal); // column 0 of the next line

        var edit = Assert.Single(XamlFormatter.ComputeRangeEdits(input, start, end, Default));
        Assert.Equal("<Button Content=\"b\" />", edit.NewText);

        string expected =
            "<Page>\n" +
            "  <Button Content=\"b\" />\n" +
            "  <TextBox   Text=\"c\"/>\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.FormatRange(input, start, end, Default));
    }

    [Fact]
    public void FormatRange_over_the_root_span_equals_Format_when_the_document_ends_with_one_newline()
    {
        string input = "<Page>\n  <Grid><TextBlock Text=\"a\"/></Grid>\n</Page>\n";

        int end = input.LastIndexOf('>') + 1; // just past </Page>

        Assert.Equal(
            XamlFormatter.Format(input, Default),
            XamlFormatter.FormatRange(input, 0, end, Default));
    }

    [Fact]
    public void FormatRange_over_the_root_span_equals_Format_minus_the_trailing_newline_without_one()
    {
        string input = "<Page>\n  <Grid><TextBlock Text=\"a\"/></Grid>\n</Page>";

        string ranged = XamlFormatter.FormatRange(input, 0, input.Length, Default);

        // FormatRange adds no trailing newline of its own; Format always ends the document with
        // exactly one. That single newline is the whole difference.
        Assert.Equal(XamlFormatter.Format(input, Default), ranged + "\n");
    }

    [Fact]
    public void FormatRange_preserves_CRLF_line_endings_in_the_replacement()
    {
        string input = "<Page>\r\n  <Grid><TextBlock Text=\"a\"/></Grid>\r\n</Page>\r\n";

        int start = input.IndexOf("  <Grid", StringComparison.Ordinal);
        int end = input.IndexOf('\r', start);

        string output = XamlFormatter.FormatRange(input, start, end, Default);

        Assert.Contains("  <Grid>\r\n      <TextBlock Text=\"a\" />\r\n  </Grid>", output);
        Assert.DoesNotContain("\n", output.Replace("\r\n", string.Empty));
    }

    [Fact]
    public void FormatRange_on_a_malformed_document_returns_it_unchanged()
    {
        string input = "<Page>\n  <Grid>\n</Page>\n"; // Grid never closed -> UNO0001

        Assert.Empty(XamlFormatter.ComputeRangeEdits(input, 0, input.Length, Default));
        Assert.Equal(input, XamlFormatter.FormatRange(input, 0, input.Length, Default));
    }

    [Fact]
    public void FormatRange_treats_a_selected_non_root_element_as_non_root_even_with_xmlns()
    {
        // Rule 3 (root xmlns block, always one per line) applies to the DOCUMENT root only. A
        // non-root element that happens to carry an xmlns declaration is formatted by rule 4:
        // xmlns sorts alphabetically among the ordinary attributes and the tag stays on one line
        // because three attributes is not over the threshold.
        string input =
            "<Page>\n" +
            "  <Grid xmlns:local=\"using:X\" Foo=\"1\" Bar=\"2\" />\n" +
            "</Page>\n";

        int start = input.IndexOf("  <Grid", StringComparison.Ordinal);
        int end = input.IndexOf('\n', start);

        string expected =
            "<Page>\n" +
            "  <Grid Bar=\"2\" Foo=\"1\" xmlns:local=\"using:X\" />\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.FormatRange(input, start, end, Default));
    }

    [Fact]
    public void FormatRange_prints_the_subtree_relative_to_the_elements_original_column()
    {
        // Three spaces - deliberately not a multiple of the four-space indent unit. The leading
        // whitespace lives OUTSIDE the replaced span, so the element does not move; its children
        // and its end tag are laid out relative to the column it is actually at, which is what
        // keeps the start and end tags lined up with each other.
        string input = "<Page>\n   <Grid><TextBlock Text=\"a\"/></Grid>\n</Page>\n";

        int start = input.IndexOf("   <Grid", StringComparison.Ordinal);
        int end = input.IndexOf('\n', start);

        string expected =
            "<Page>\n" +
            "   <Grid>\n" +
            "       <TextBlock Text=\"a\" />\n" +
            "   </Grid>\n" +
            "</Page>\n";

        Assert.Equal(expected, XamlFormatter.FormatRange(input, start, end, Default));
    }

    [Fact]
    public void FormatRange_aligns_over_threshold_attributes_under_the_original_column()
    {
        string input = "<Page>\n  <Grid A=\"1\" B=\"2\" C=\"3\" D=\"4\" />\n</Page>\n";
        string pad = new string(' ', "  <Grid".Length + 1);

        string expected =
            "<Page>\n" +
            "  <Grid A=\"1\"\n" +
            pad + "B=\"2\"\n" +
            pad + "C=\"3\"\n" +
            pad + "D=\"4\" />\n" +
            "</Page>\n";

        int start = input.IndexOf("  <Grid", StringComparison.Ordinal);
        int end = input.IndexOf('\n', start);

        Assert.Equal(expected, XamlFormatter.FormatRange(input, start, end, Default));
    }

    [Fact]
    public void ComputeRangeEdits_returns_one_edit_per_replaced_element_span()
    {
        // The handler turns each of these into one LSP TextEdit, so the spans have to be the
        // elements' ORIGINAL spans (what gets replaced) and applying them from the end backwards
        // has to reproduce FormatRange's own output exactly.
        string input =
            "<Page>\n" +
            "  <Button    Content=\"b\"/>\n" +
            "  <TextBox   Text=\"c\"/>\n" +
            "</Page>\n";

        int start = input.IndexOf("  <Button", StringComparison.Ordinal);
        int end = input.IndexOf("</Page>", StringComparison.Ordinal);

        var edits = XamlFormatter.ComputeRangeEdits(input, start, end, Default);

        Assert.Equal(2, edits.Count);
        Assert.Equal("<Button    Content=\"b\"/>", input.Substring(edits[0].Span.Start, edits[0].Span.Length));
        Assert.Equal("<TextBox   Text=\"c\"/>", input.Substring(edits[1].Span.Start, edits[1].Span.Length));
        Assert.Equal("<Button Content=\"b\" />", edits[0].NewText);
        Assert.Equal("<TextBox Text=\"c\" />", edits[1].NewText);
        Assert.True(edits[0].Span.End <= edits[1].Span.Start, "edits must be disjoint and in document order");

        var sb = new StringBuilder(input);
        for (int i = edits.Count - 1; i >= 0; i--)
        {
            sb.Remove(edits[i].Span.Start, edits[i].Span.Length).Insert(edits[i].Span.Start, edits[i].NewText);
        }

        Assert.Equal(XamlFormatter.FormatRange(input, start, end, Default), sb.ToString());
    }

    // Every whole line, every adjacent line pair, half-lines, the whole document, and a few
    // deliberately degenerate ranges (empty, out of bounds) - the set every FormatRange sweep
    // below runs over.
    private static IEnumerable<(int Start, int End)> CandidateRanges(string text)
    {
        yield return (0, text.Length);
        yield return (0, int.MaxValue);
        yield return (-25, int.MaxValue);
        yield return (0, 0);
        yield return (text.Length, text.Length);

        var lineStarts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lineStarts.Add(i + 1);
            }
        }

        for (int i = 0; i < lineStarts.Count; i++)
        {
            int lineEnd = i + 1 < lineStarts.Count ? lineStarts[i + 1] : text.Length;
            yield return (lineStarts[i], lineEnd);
            yield return (lineStarts[i] + ((lineEnd - lineStarts[i]) / 2), lineEnd);

            if (i + 2 < lineStarts.Count)
            {
                yield return (lineStarts[i], lineStarts[i + 2]);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void FormatRange_is_idempotent_over_every_candidate_range(string name, string text)
    {
        foreach (var (start, end) in CandidateRanges(text))
        {
            string once = XamlFormatter.FormatRange(text, start, end, Default);
            string twice = XamlFormatter.FormatRange(once, start, end, Default);

            Assert.True(once == twice, $"'{name}' [{start},{end}) did not round-trip stably through FormatRange().");
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void FormatRange_preserves_rendered_text_content_over_every_candidate_range(string name, string text)
    {
        // The same content-preservation invariant Format() is held to (see
        // Rule9_Rendered_text_content_is_preserved_modulo_whitespace_collapsing), applied to
        // range formatting: whatever a XAML consumer would render must be unchanged, whichever
        // subset of elements the range happened to select.
        string expected = CollapsedText(text);

        foreach (var (start, end) in CandidateRanges(text))
        {
            string formatted = XamlFormatter.FormatRange(text, start, end, Default);

            Assert.True(
                expected == CollapsedText(formatted),
                $"'{name}' [{start},{end}): rendered text content changed (expected '{expected}', " +
                $"got '{CollapsedText(formatted)}').");
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void FormatRange_never_throws_for_arbitrary_ranges(string name, string text)
    {
        var random = new Random(20260821);

        for (int i = 0; i < 200; i++)
        {
            int start = random.Next(-text.Length - 10, text.Length + 10);
            int end = random.Next(-text.Length - 10, text.Length + 10);

            var exception = Record.Exception(() => XamlFormatter.FormatRange(text, start, end, Default));
            Assert.True(exception is null, $"'{name}' [{start},{end}) threw: {exception}");
        }

        (int Start, int End)[] extremes =
        {
            (int.MinValue, int.MaxValue), (int.MaxValue, int.MinValue), (-1, -1),
            (int.MinValue, int.MinValue), (int.MaxValue, int.MaxValue),
        };

        foreach (var (start, end) in extremes)
        {
            var exception = Record.Exception(() => XamlFormatter.FormatRange(text, start, end, Default));
            Assert.True(exception is null, $"'{name}' [{start},{end}) threw: {exception}");

            var editsException = Record.Exception(() => XamlFormatter.ComputeRangeEdits(text, start, end, Default));
            Assert.True(editsException is null, $"'{name}' [{start},{end}) threw computing edits: {editsException}");
        }
    }

    [Fact]
    public void FormatRange_never_throws_on_out_of_range_offsets()
    {
        string input = "<Page><Grid /></Page>";
        var exception = Record.Exception(() => XamlFormatter.FormatRange(input, -100, 100_000, Default));
        Assert.Null(exception);
    }

    [Fact]
    public void FormatRange_never_throws_on_null_input()
    {
        var exception = Record.Exception(() => XamlFormatter.FormatRange(null!, 0, 10, Default));
        Assert.Null(exception);
        Assert.Equal(string.Empty, XamlFormatter.FormatRange(null!, 0, 10, Default));
    }

    [Fact]
    public void FormatRange_is_a_no_op_when_the_document_is_already_formatted()
    {
        string alreadyFormatted = XamlFormatter.Format("<Page><Grid><TextBlock Text=\"hi\" /></Grid></Page>", Default);

        string result = XamlFormatter.FormatRange(alreadyFormatted, 0, alreadyFormatted.Length, Default);

        Assert.Equal(alreadyFormatted, result);
    }

    [Fact]
    public void FormatRange_leaves_a_multi_line_element_alone_when_only_its_first_line_is_selected()
    {
        // The v1 behavior this replaces reformatted the WHOLE document as soon as a selection's
        // line count would change. Now a selection that contains no complete element changes
        // nothing at all - the rest of the document is never collateral.
        string input = "<Page>\n  <Grid A=\"1\" B=\"2\" C=\"3\" D=\"4\">\n    <TextBlock Text=\"a\"/>\n  </Grid>\n</Page>";

        string ranged = XamlFormatter.FormatRange(input, 0, 8, Default); // "<Page>\n  " -> lines 0-1

        Assert.Equal(input, ranged);
        Assert.NotEqual(XamlFormatter.Format(input, Default), ranged);
    }
}
