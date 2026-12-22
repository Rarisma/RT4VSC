using UnoLsp.Features.Completion;
using UnoLsp.Parsing;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The seven classification cases, plus the edge cases that decide the
/// scanner's shape: a '&gt;' inside a quoted value (a pure backward scan would misread it as the
/// end of the tag), comments, and out-of-range offsets.
/// </summary>
public class XamlContextResolverTests
{
    private static XamlContext Resolve(string text, int offset) =>
        XamlContextResolver.Resolve(XamlDocument.Parse(text), offset);

    private static int After(string text, string marker) =>
        text.IndexOf(marker, StringComparison.Ordinal) + marker.Length;

    [Fact]
    public void Right_after_open_angle_is_element_name()
    {
        const string text = "<Page>\n  <\n</Page>";

        var ctx = Resolve(text, After(text, "  <"));

        Assert.Equal(XamlContextKind.ElementName, ctx.Kind);
        Assert.Equal("Page", ctx.Parent?.Name);
        Assert.Null(ctx.ElementPrefix);
        Assert.Null(ctx.AttributeName);
    }

    [Fact]
    public void Partial_element_name_is_element_name()
    {
        const string text = "<Page>\n  <Tex\n</Page>";

        var ctx = Resolve(text, After(text, "<Tex"));

        Assert.Equal(XamlContextKind.ElementName, ctx.Kind);
        Assert.Equal("Tex", ctx.Element?.Name);
        Assert.Equal("Page", ctx.Parent?.Name);
        Assert.Null(ctx.ElementPrefix);
    }

    [Fact]
    public void Partial_prefixed_element_name_reports_the_typed_prefix()
    {
        const string text = "<Page>\n  <controls:Bad\n</Page>";

        var ctx = Resolve(text, After(text, "controls:Bad"));

        Assert.Equal(XamlContextKind.ElementName, ctx.Kind);
        Assert.Equal("controls", ctx.ElementPrefix);
    }

    [Fact]
    public void Inside_tag_after_whitespace_is_attribute_name()
    {
        const string text = "<Page>\n  <TextBlock \n</Page>";

        var ctx = Resolve(text, After(text, "<TextBlock "));

        Assert.Equal(XamlContextKind.AttributeName, ctx.Kind);
        Assert.Equal("TextBlock", ctx.Element?.Name);
        Assert.Null(ctx.AttributeName);
    }

    [Fact]
    public void Partial_attribute_name_is_reported_as_the_attribute_name()
    {
        const string text = "<Page>\n  <TextBlock Vis\n</Page>";

        var ctx = Resolve(text, After(text, "TextBlock Vis"));

        Assert.Equal(XamlContextKind.AttributeName, ctx.Kind);
        Assert.Equal("Vis", ctx.AttributeName);
        Assert.Equal("TextBlock", ctx.Element?.Name);
    }

    [Fact]
    public void After_a_closed_attribute_value_is_attribute_name_again()
    {
        const string text = "<Page><TextBlock Text=\"a\" /></Page>";

        var ctx = Resolve(text, After(text, "Text=\"a\" "));

        Assert.Equal(XamlContextKind.AttributeName, ctx.Kind);
        Assert.Equal("TextBlock", ctx.Element?.Name);
    }

    [Fact]
    public void Inside_an_attribute_value_is_attribute_value()
    {
        const string text = "<Page>\n  <TextBlock Text=\"hello\" />\n</Page>";

        var ctx = Resolve(text, After(text, "hel"));

        Assert.Equal(XamlContextKind.AttributeValue, ctx.Kind);
        Assert.Equal("TextBlock", ctx.Element?.Name);
        Assert.Equal("Text", ctx.AttributeName);
        Assert.Equal("hel", ctx.ValueTextBeforeCursor);
        Assert.Null(ctx.MarkupExtension);
    }

    [Fact]
    public void Inside_an_unterminated_markup_extension_reports_the_innermost_node()
    {
        const string text = "<Page>\n  <TextBlock Text=\"{Binding T\" />\n</Page>";

        var ctx = Resolve(text, After(text, "{Binding T"));

        Assert.Equal(XamlContextKind.AttributeValue, ctx.Kind);
        Assert.Equal("Text", ctx.AttributeName);
        Assert.Equal("{Binding T", ctx.ValueTextBeforeCursor);
        Assert.NotNull(ctx.MarkupExtension);
        Assert.Equal("Binding", ctx.MarkupExtension!.Name);
    }

    [Fact]
    public void Inside_a_nested_markup_extension_reports_the_inner_extension()
    {
        const string text = "<Page>\n  <TextBlock Text=\"{Binding Converter={StaticResource A\" />\n</Page>";

        var ctx = Resolve(text, After(text, "{StaticResource A"));

        Assert.Equal(XamlContextKind.AttributeValue, ctx.Kind);
        Assert.Equal("StaticResource", ctx.MarkupExtension?.Name);
    }

    [Fact]
    public void After_closing_slash_is_closing_tag_name()
    {
        const string text = "<Page>\n  <Grid></Gr\n</Page>";

        var ctx = Resolve(text, After(text, "</Gr"));

        Assert.Equal(XamlContextKind.ClosingTagName, ctx.Kind);
        Assert.Equal("Grid", ctx.Element?.Name);
    }

    // Regression: an end tag has no attributes, so a caret past its name must not be answered
    // with the attribute-name context (which hands back the whole attached-property + directive set).
    [Fact]
    public void Caret_past_the_name_inside_an_end_tag_is_still_a_closing_tag_name()
    {
        const string text = "<Page><Grid></Grid ></Page>";

        var ctx = Resolve(text, After(text, "</Grid "));

        Assert.Equal(XamlContextKind.ClosingTagName, ctx.Kind);
        Assert.Equal("Grid", ctx.Element?.Name);
        Assert.Null(ctx.AttributeName);
    }

    // Regression: an unterminated quote used to keep the scanner in AttributeValue state for the
    // whole rest of the document, so a caret in the NEXT element's value reported the PREVIOUS
    // element's tag.
    [Fact]
    public void An_unterminated_attribute_value_does_not_desync_the_rest_of_the_document()
    {
        const string text = "<TextBlock Text=\"abc />\n<Grid Width=\"10\" />";

        var ctx = Resolve(text, After(text, "Width=\"1"));

        Assert.Equal(XamlContextKind.AttributeValue, ctx.Kind);
        Assert.Equal("Width", ctx.AttributeName);
        Assert.Equal("Grid", ctx.Element?.Name);
        Assert.Equal("1", ctx.ValueTextBeforeCursor);
    }

    // The same recovery, driven by '<' rather than the newline: the next tag opens on the same line.
    [Fact]
    public void An_unterminated_attribute_value_ends_at_the_next_open_angle()
    {
        const string text = "<TextBlock Text=\"abc /><Grid Width=\"10\" />";

        var ctx = Resolve(text, After(text, "Width=\"1"));

        Assert.Equal(XamlContextKind.AttributeValue, ctx.Kind);
        Assert.Equal("Width", ctx.AttributeName);
    }

    [Fact]
    public void Inside_a_prefixed_xmlns_value_is_xmlns_value()
    {
        const string text = "<Page xmlns:foo=\"http://x\" />";

        var ctx = Resolve(text, After(text, "http"));

        Assert.Equal(XamlContextKind.XmlnsValue, ctx.Kind);
        Assert.Equal("xmlns:foo", ctx.AttributeName);
        Assert.Equal("Page", ctx.Element?.Name);
        Assert.Equal("http", ctx.ValueTextBeforeCursor);
    }

    [Fact]
    public void Inside_a_default_xmlns_value_is_xmlns_value()
    {
        const string text = "<Page xmlns=\"http://x\" />";

        var ctx = Resolve(text, After(text, "http"));

        Assert.Equal(XamlContextKind.XmlnsValue, ctx.Kind);
        Assert.Equal("xmlns", ctx.AttributeName);
    }

    [Fact]
    public void Element_content_is_text()
    {
        const string text = "<Page>\n  <Grid>\n    \n  </Grid>\n</Page>";

        var ctx = Resolve(text, After(text, "<Grid>\n  "));

        Assert.Equal(XamlContextKind.Text, ctx.Kind);
    }

    // A '>' is legal inside an attribute value; a naive "scan back to the nearest < or >"
    // classifier would decide the cursor sits outside any tag here and answer Text.
    [Fact]
    public void Greater_than_inside_a_quoted_value_does_not_end_the_tag()
    {
        const string text = "<Page Title=\"a > b\" />";

        var ctx = Resolve(text, After(text, "a > "));

        Assert.Equal(XamlContextKind.AttributeValue, ctx.Kind);
        Assert.Equal("Title", ctx.AttributeName);
        Assert.Equal("a > ", ctx.ValueTextBeforeCursor);
    }

    [Fact]
    public void Inside_a_comment_is_text()
    {
        const string text = "<Page>\n  <!-- <TextBlock -->\n</Page>";

        var ctx = Resolve(text, After(text, "<!-- <TextBl"));

        Assert.Equal(XamlContextKind.Text, ctx.Kind);
    }

    [Fact]
    public void Out_of_range_offsets_are_clamped_and_never_throw()
    {
        const string text = "<Page />";

        Assert.Equal(XamlContextKind.Text, XamlContextResolver.Resolve(XamlDocument.Parse(text), -5).Kind);
        Assert.Equal(XamlContextKind.Text, XamlContextResolver.Resolve(XamlDocument.Parse(text), 9999).Kind);
        Assert.Equal(XamlContextKind.Text, XamlContextResolver.Resolve(XamlDocument.Parse(string.Empty), 0).Kind);
    }

    // The caret between the '<' and the '/' of an end tag puts the start of the name AFTER the
    // caret - a slice that has to be clamped at both ends, not just at the document's length.
    [Fact]
    public void Caret_between_open_angle_and_closing_slash_is_a_closing_tag_name()
    {
        const string text = "<Page></Page>";

        var ctx = Resolve(text, text.IndexOf("</", StringComparison.Ordinal) + 1);

        Assert.Equal(XamlContextKind.ClosingTagName, ctx.Kind);
        Assert.Null(ctx.ElementPrefix);
    }

    [Fact]
    public void Every_offset_of_malformed_markup_resolves_without_throwing()
    {
        string[] malformed =
        {
            string.Empty, "<", "</", "< /", "<<<>>>", "<Page", "<Page ", "<Page a=", "<Page a=\"",
            "<Page a='b", "<!-- <Page", "<?xml", "<![CDATA[<Page", "<!DOCTYPE x>", "<Page>{{{{",
            "\"\"\"", "<Page x:=\"\" />", "</ Page>", "<:x />", "<a:b:c />",
        };

        foreach (var text in malformed)
        {
            var doc = XamlDocument.Parse(text);
            for (int offset = -2; offset <= text.Length + 2; offset++)
            {
                Assert.NotNull(XamlContextResolver.Resolve(doc, offset));
            }
        }
    }
}
