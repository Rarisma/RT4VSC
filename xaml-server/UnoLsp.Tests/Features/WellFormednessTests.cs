using UnoLsp.Features.Diagnostics;
using UnoLsp.Parsing;
namespace UnoLsp.Tests.Features;

public class WellFormednessTests
{
    private static IReadOnlyList<XamlDiagnostic> Run(string s) => WellFormednessAnalyzer.Analyze(XamlDocument.Parse(s));

    [Fact]
    public void Clean_document_produces_no_diagnostics() =>
        Assert.Empty(Run("<Page><Grid><TextBlock Text=\"hi\" /></Grid></Page>"));

    [Fact]
    public void Mismatched_end_tag_flagged()
    {
        var d = Run("<Page><Grid></Grod></Page>");
        Assert.Contains(d, x => x.Code == "UNO0001");
    }

    [Fact]
    public void Missing_end_tag_flagged()
    {
        var d = Run("<Page><Grid></Page>");
        Assert.Contains(d, x => x.Code == "UNO0001");
    }

    [Fact]
    public void Duplicate_attribute_flagged()
    {
        var d = Run("<Page><TextBlock Text=\"a\" Text=\"b\" /></Page>");
        Assert.Contains(d, x => x.Code == "UNO0002");
    }

    [Fact]
    public void Malformed_markup_extension_flagged()
    {
        var d = Run("<Page><TextBlock Text=\"{Binding Title\" /></Page>");
        Assert.Contains(d, x => x.Code == "UNO0003");
    }

    // --- Edge cases ---

    [Fact]
    public void Self_closing_element_is_never_flagged_for_end_tag_issues()
    {
        // Self-closing elements (<Grid />) have no end tag at all; the tolerant parser
        // represents them as a distinct node kind (XmlEmptyElementSyntax) with no StartTag/EndTag
        // pair, so there is nothing to compare - they must never produce UNO0001.
        var d = Run("<Page><Grid /></Page>");
        Assert.Empty(d);
    }

    [Fact]
    public void Nested_malformed_extension_flagged_even_when_outer_extension_is_well_formed()
    {
        // MarkupExtensionNode.Errors is node-local: the outer "Binding" extension here
        // closes cleanly with its own '}' (zero errors on the root node); it's the *nested*
        // anonymous extension bound to Source ("{}", missing a name) that is broken. This proves
        // the analyzer walks the whole tree (root Errors + every Members[].NestedValue,
        // recursively) rather than only checking the outermost node.
        //
        // (Note: the obvious sample "{Binding Source={StaticResource }" was
        // checked against the real parser and actually produces the *opposite* shape - an
        // unterminated outer "Binding" with a well-formed nested "StaticResource" - because a
        // single trailing '}' always closes the innermost currently-open extension first.
        // This test uses a construction that genuinely puts the
        // error on the nested node.)
        //
        // "{ }" rather than "{}": a bare "{}" in a member value is the literal-brace escape
        // (StringFormat={}{0:N2}), i.e. valid; a brace pair holding only whitespace is an
        // extension with no name.
        const string content = "{Binding Source={ }, Path=Foo}";
        string xaml = $"<Page><TextBlock Text=\"{content}\" /></Page>";

        var d = Run(xaml);
        var diagnostic = Assert.Single(d, x => x.Code == "UNO0003");

        // UNO0003's span is the *whole* attribute value (inside the quotes), regardless
        // of which node in the tree actually carries the error.
        Assert.Equal(xaml.IndexOf(content, StringComparison.Ordinal), diagnostic.Span.Start);
        Assert.Equal(content.Length, diagnostic.Span.Length);
    }
}
