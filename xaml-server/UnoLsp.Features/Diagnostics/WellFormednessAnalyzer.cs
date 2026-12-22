using Microsoft.Language.Xml;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Diagnostics;

/// <summary>
/// Structural well-formedness checks over a parsed <see cref="XamlDocument"/>: mismatched or
/// missing end tags (<c>UNO0001</c>), duplicate attributes (<c>UNO0002</c>), and malformed
/// markup-extension attribute values (<c>UNO0003</c>).
///
/// Pure and static: takes a document, returns a diagnostic list, mutates nothing, and never
/// throws — a malformed document produces diagnostics, not exceptions, mirroring the tolerant
/// style of the rest of UnoLsp.Parsing.
/// </summary>
public static class WellFormednessAnalyzer
{
    public static IReadOnlyList<XamlDiagnostic> Analyze(XamlDocument doc)
    {
        var diagnostics = new List<XamlDiagnostic>();

        // Descendants() yields every element, including property-element nodes like
        // Grid.RowDefinitions alongside ordinary object elements - all three checks apply to
        // them uniformly, so no special-casing is needed for names containing a '.'.
        foreach (var element in doc.Descendants())
        {
            CheckEndTag(element, diagnostics);
            CheckDuplicateAttributes(element, diagnostics);
            CheckMarkupExtensionAttributes(element, diagnostics);
        }

        return diagnostics;
    }

    // Self-closing elements (XmlEmptyElementSyntax, e.g. <Grid />) have no end tag at all and
    // are structurally a different node kind - they are simply skipped here, never flagged.
    //
    // For a paired element (XmlElementSyntax), Microsoft.Language.Xml's tolerant parser always
    // produces an EndTag node, even when none was written in the source: a genuinely missing
    // end tag comes back as a zero-width, empty-named *synthetic* node (Width == 0, Name ==
    // ""), positioned right where recovery gave up. That synthetic node's empty name already
    // fails a plain name-equality check against the start tag's name, so "missing" and
    // "mismatched" (e.g. "Grod" vs "Grid") are both caught by the same comparison - no separate
    // code path is needed to tell them apart structurally (only the message text differs).
    private static void CheckEndTag(IXmlElementSyntax element, List<XamlDiagnostic> diagnostics)
    {
        if (element is not XmlElementSyntax paired)
        {
            return;
        }

        string startName = paired.StartTag?.Name ?? paired.Name ?? string.Empty;
        string endName = paired.EndTag?.Name ?? string.Empty;

        if (string.Equals(startName, endName, StringComparison.Ordinal))
        {
            return;
        }

        var nameNode = paired.StartTag?.NameNode;
        var span = nameNode is not null ? ToSpan(nameNode.Span) : ToSpan(paired.Span);

        bool missing = paired.EndTag is null || paired.EndTag.Width == 0;
        string message = missing
            ? $"'{startName}' is missing a matching end tag."
            : $"End tag '</{endName}>' does not match start tag '<{startName}>'.";

        diagnostics.Add(new XamlDiagnostic(span, "UNO0001", message, XamlDiagnosticSeverity.Error));
    }

    // Attributes are grouped by full name (prefix:local, e.g. "x:Name"); every occurrence after
    // the first is flagged, at that occurrence's own name span (that is, on the SECOND
    // occurrence - the first Add() to the seen-set always succeeds and is never flagged).
    private static void CheckDuplicateAttributes(IXmlElementSyntax element, List<XamlDiagnostic> diagnostics)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var attribute in element.Attributes)
        {
            string name = attribute.Name ?? string.Empty;
            if (!seen.Add(name))
            {
                diagnostics.Add(new XamlDiagnostic(
                    ToSpan(attribute.NameNode.Span),
                    "UNO0002",
                    $"Duplicate attribute '{name}'.",
                    XamlDiagnosticSeverity.Error));
            }
        }
    }

    // Every attribute value that opens a markup extension is parsed; if ANY node in that
    // extension's tree - the root, or any nested extension reachable through a member's
    // NestedValue, at any depth - recorded an error, exactly one UNO0003 is raised, over the
    // WHOLE attribute value span (inside the quotes), regardless of which node the error
    // actually lives on. MarkupExtensionNode.Errors is node-local: a broken nested
    // extension's error sits on the nested node only, so root-only checking would miss it.
    private static void CheckMarkupExtensionAttributes(IXmlElementSyntax element, List<XamlDiagnostic> diagnostics)
    {
        foreach (var attribute in element.Attributes)
        {
            string value = attribute.Value ?? string.Empty;
            if (!MarkupExtensionParser.IsMarkupExtension(value))
            {
                continue;
            }

            var valueNode = attribute.ValueNode;
            if (valueNode is null)
            {
                continue;
            }

            // The content span is the value's text strictly between its quotes - this is also
            // exactly the coordinate space MarkupExtensionParser.Parse's baseOffset expects,
            // since `value` (attribute.Value) is that same unquoted content.
            int contentStart = valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
            int contentEnd = valueNode.EndQuoteToken?.Span.Start ?? valueNode.Span.End;
            if (contentEnd < contentStart)
            {
                contentEnd = contentStart;
            }

            var node = MarkupExtensionParser.Parse(value, contentStart);
            if (node is null || !HasAnyError(node))
            {
                continue;
            }

            var errors = new List<string>();
            CollectErrors(node, errors);

            diagnostics.Add(new XamlDiagnostic(
                new Span(contentStart, contentEnd - contentStart),
                "UNO0003",
                string.Join(" ", errors),
                XamlDiagnosticSeverity.Error));
        }
    }

    private static bool HasAnyError(MarkupExtensionNode node)
    {
        if (node.Errors.Count > 0)
        {
            return true;
        }

        foreach (var member in node.Members)
        {
            if (member.NestedValue is { } nested && HasAnyError(nested))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectErrors(MarkupExtensionNode node, List<string> into)
    {
        into.AddRange(node.Errors);
        foreach (var member in node.Members)
        {
            if (member.NestedValue is { } nested)
            {
                CollectErrors(nested, into);
            }
        }
    }

    private static Span ToSpan(TextSpan span) => new(span.Start, span.Length);
}
