using Microsoft.Language.Xml;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Symbols;

/// <summary>
/// One node in a XAML document's outline: an object element (<c>Grid</c>, <c>TextBlock</c>) or a
/// property element (<c>Grid.RowDefinitions</c>) alike - the two are told apart later, by the LSP
/// handler that maps this tree to <c>DocumentSymbol</c>, via the '.' in <see cref="Name"/>.
///
/// <see cref="Span"/> is the whole element (open tag through close tag, or the whole self-closing
/// tag); <see cref="SelectionSpan"/> is just the tag name - what an editor highlights when the
/// symbol is clicked in the Outline view or a breadcrumb. <see cref="Detail"/> is the element's
/// <c>x:Name</c> or <c>x:Key</c> value when it declares one, else null. <see cref="Children"/>
/// holds this element's direct child elements, each built the same way - the tree nests exactly
/// as the document's elements nest.
/// </summary>
public sealed record XamlSymbol(string Name, string? Detail, Span Span, Span SelectionSpan, List<XamlSymbol> Children);

/// <summary>
/// Builds the outline tree for a parsed <see cref="XamlDocument"/> (<c>textDocument/documentSymbol</c>
/// - VS Code's Outline view and breadcrumbs).
///
/// Recursive by construction: each <see cref="XamlSymbol"/> is built from one
/// <c>IXmlElementSyntax</c>'s DIRECT children (<c>element.Elements</c>), not from
/// <c>Descendants()</c> - <c>Descendants()</c> yields every element in the document as one flat
/// depth-first sequence, which is exactly what a diagnostics pass over "every element" wants
/// but would destroy the parent/child nesting an outline needs. Walking
/// <c>element.Elements</c> and recursing is what keeps property-element nodes like
/// <c>Grid.RowDefinitions</c> nested under their owner, with their own children nested under
/// them in turn, instead of flattened into a single-level list.
///
/// Pure and static, like <c>WellFormednessAnalyzer</c>: takes a document, returns a tree, mutates
/// nothing. Never throws - <c>Microsoft.Language.Xml</c>'s tolerant parser always recovers at
/// least a partial element tree, and that partial tree is exactly what gets walked here,
/// so a malformed document yields a partial outline rather than an exception.
/// </summary>
public static class DocumentSymbolBuilder
{
    public static IReadOnlyList<XamlSymbol> Build(XamlDocument doc)
    {
        var root = doc.RootElement;
        return root is null
            ? Array.Empty<XamlSymbol>()
            : new[] { BuildSymbol(doc, root) };
    }

    private static XamlSymbol BuildSymbol(XamlDocument doc, IXmlElementSyntax element)
    {
        var children = new List<XamlSymbol>();
        foreach (var child in element.Elements)
        {
            children.Add(BuildSymbol(doc, child));
        }

        return new XamlSymbol(
            element.Name ?? string.Empty,
            GetDetail(doc, element),
            ToSpan(element.AsNode.Span),
            ToSpan(element.NameNode.Span),
            children);
    }

    // x:Name / x:Key detection is XamlDirectives' shared rule: the prefix must resolve to the XAML
    // namespace via the document's own xmlns declarations - never the hardcoded literal "x", since
    // a document could alias it to something else - EXCEPT in a document that declares no xmlns
    // anywhere in scope at all (a bare snippet with no root xmlns block, like this class's own test
    // fixtures), where the literal "x" is accepted so those still get a Detail. Whichever of the
    // two directives comes first in document order wins.
    private static string? GetDetail(XamlDocument doc, IXmlElementSyntax element)
    {
        var namespaces = doc.GetNamespaces(element);

        foreach (var attribute in element.Attributes)
        {
            if (XamlDirectives.DirectiveLocalName(namespaces, attribute) is "Name" or "Key")
            {
                return attribute.Value;
            }
        }

        return null;
    }

    private static Span ToSpan(TextSpan span) => new(span.Start, span.Length);
}
