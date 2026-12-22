using Microsoft.Language.Xml;

namespace UnoLsp.Parsing;

/// <summary>
/// The one place that decides whether an attribute is a XAML-language directive
/// (<c>x:Name</c>, <c>x:Key</c>, <c>x:Class</c>, <c>x:Uid</c>, ...). Every feature that used to
/// carry its own copy of this test - the XAML index, the document outline, go-to-definition and
/// references, completion, the metadata diagnostics and the semantic-token classifier - now asks
/// here, so they can never drift apart again.
///
/// <b>The rule.</b> An attribute is a directive when its prefix resolves, through the document's
/// own xmlns declarations in scope at that element (<see cref="XamlDocument.GetNamespaces"/>),
/// to <see cref="UnoNamespaces.Xaml"/>. The literal prefix <c>"x"</c> is never assumed: a
/// document is free to bind the XAML namespace to any prefix, and equally free to bind <c>x</c>
/// to something else. The single exception is a document that declares NO xmlns at all in scope
/// - not a default one, not a prefixed one - the shape of a bare snippet with no root xmlns
/// block (a unit-test fixture, a fragment pasted into an empty file). There, with nothing to
/// resolve against, the literal <c>"x"</c> is accepted as the XAML prefix. As soon as any xmlns
/// is declared in scope the fallback switches off: an unbound <c>x:</c> in a document that
/// declares other namespaces is a mistake, not a convention.
///
/// "In scope" is the merged table walking from the element up to the root, so a declaration on
/// any ancestor counts, and a nearer re-declaration of the same prefix wins - exactly
/// <see cref="XamlDocument.GetNamespaces"/>' own semantics.
/// </summary>
public static class XamlDirectives
{
    private const string ConventionalPrefix = "x";

    /// <summary>
    /// Whether <paramref name="prefix"/> denotes the XAML-language namespace under
    /// <paramref name="namespaces"/>: bound to <see cref="UnoNamespaces.Xaml"/>, or the literal
    /// <c>"x"</c> when <paramref name="namespaces"/> holds no declaration at all (see the class
    /// remarks for the fallback rule).
    /// </summary>
    public static bool IsXamlNamespacePrefix(XamlNamespaces namespaces, string prefix) =>
        namespaces.PrefixToUri.Count == 0
            ? prefix == ConventionalPrefix
            : namespaces.UriFor(prefix) == UnoNamespaces.Xaml;

    /// <summary>
    /// The directive's local name - <c>"Name"</c>, <c>"Key"</c>, <c>"Class"</c>, ... - when
    /// <paramref name="attribute"/> is a XAML-language directive under <paramref name="namespaces"/>
    /// (the table in effect at the attribute's own element), or null when it is anything else: a
    /// member, an xmlns declaration, an attribute behind some other prefix. Callers compare the
    /// result against the directive(s) they care about.
    /// </summary>
    public static string? DirectiveLocalName(XamlNamespaces namespaces, XmlAttributeSyntax attribute)
    {
        var nameNode = attribute.NameNode;
        string prefix = nameNode?.Prefix ?? string.Empty;
        string localName = nameNode?.LocalName ?? string.Empty;

        if (localName.Length == 0)
        {
            return null;
        }

        return IsXamlNamespacePrefix(namespaces, prefix) ? localName : null;
    }

    /// <summary>
    /// The value of the root element's <c>x:Class</c> directive - the full name of the
    /// code-behind class - or null when the document has no root element or the root carries no
    /// such directive. The first matching attribute in document order is the one reported.
    /// </summary>
    public static string? RootClassName(XamlDocument doc)
    {
        if (doc.RootElement is not { } root)
        {
            return null;
        }

        var namespaces = doc.GetNamespaces(root);
        foreach (var attribute in root.Attributes)
        {
            if (DirectiveLocalName(namespaces, attribute) == "Class")
            {
                return attribute.Value;
            }
        }

        return null;
    }
}
