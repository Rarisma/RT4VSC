using Microsoft.Language.Xml;

namespace UnoLsp.Parsing;

/// <summary>
/// Tolerant wrapper around a <c>Microsoft.Language.Xml</c> parse tree for one XAML document.
/// Parsing never throws, even for malformed/incomplete markup, and always yields a usable
/// (possibly partial) tree — this is the shared foundation every other server feature builds on.
/// </summary>
public sealed class XamlDocument
{
    public string Text { get; }

    public XmlDocumentSyntax Root { get; }

    private XamlDocument(string text, XmlDocumentSyntax root)
    {
        Text = text;
        Root = root;
    }

    /// <summary>
    /// Parses <paramref name="text"/> into a <see cref="XamlDocument"/>. Never throws:
    /// <c>Microsoft.Language.Xml</c>'s parser is error-tolerant by design and always
    /// returns a (possibly partial) tree for any input, including empty or garbage text.
    /// </summary>
    public static XamlDocument Parse(string text)
    {
        text ??= string.Empty;
        var root = Parser.ParseText(text);
        return new XamlDocument(text, root);
    }

    /// <summary>The root element of the document, or null if none could be recovered
    /// (e.g. empty text, or text with no recognizable element at all).</summary>
    public IXmlElementSyntax? RootElement => Root.RootSyntax;

    /// <summary>The deepest syntax node (token, trivia, or node) whose span contains
    /// <paramref name="offset"/>.</summary>
    public SyntaxNode? FindNodeAt(int offset) => SyntaxLocator.FindNode(Root, offset);

    /// <summary>
    /// The deepest element containing <paramref name="offset"/> — whether the offset sits on
    /// a tag name, inside an attribute (name or value), or in element text content. Returns
    /// null only when the offset falls outside every element (e.g. an empty/garbage document,
    /// or the very end of the file after the last closing tag).
    /// </summary>
    public IXmlElementSyntax? FindElementAt(int offset)
    {
        var node = FindNodeAt(offset);
        if (node is null)
        {
            return null;
        }

        // SyntaxLocator.FindNode always descends to a terminal token/trivia by default, so
        // `node` itself is never an element in practice — but guard the case defensively so
        // "the element itself is the deepest element containing offset" still holds if the
        // library's descent behavior ever changes.
        if (node is IXmlElementSyntax self)
        {
            return self;
        }

        // SyntaxNode.ParentElement walks up to the nearest enclosing IXmlElementSyntax,
        // which is exactly "the deepest element containing this node's position".
        return node.ParentElement;
    }

    /// <summary>
    /// The xmlns prefix table and mc:Ignorable prefixes in effect at <paramref name="scope"/>,
    /// merged by walking from <paramref name="scope"/> up to the document root. The nearest
    /// declaration of a given prefix wins; mc:Ignorable values are collected (unioned) from
    /// every element on that path, including the root.
    ///
    /// Each mc:Ignorable attribute's prefix is resolved against the namespace table as it
    /// stood at THAT attribute's own element (that element plus its ancestors) — not against
    /// the fully-merged table at <paramref name="scope"/>. A descendant between that element
    /// and <paramref name="scope"/> re-declaring the same prefix to a different URI must not
    /// retroactively change what the ancestor's own attribute meant when it was declared.
    /// </summary>
    public XamlNamespaces GetNamespaces(IXmlElementSyntax scope)
    {
        // Walk scope -> root, then process root -> scope so each element's own xmlns
        // declarations (plus everything above it) are in place before resolving that same
        // element's mc:Ignorable — nearer-to-scope elements haven't been folded in yet.
        var chain = new List<IXmlElementSyntax>();
        for (IXmlElementSyntax? current = scope; current is not null; current = current.Parent)
        {
            chain.Add(current);
        }
        chain.Reverse(); // root .. scope

        var prefixToUri = new Dictionary<string, string>(StringComparer.Ordinal);
        var ignorable = new List<string>();
        var seenIgnorable = new HashSet<string>(StringComparer.Ordinal);

        foreach (var element in chain)
        {
            var ignorableHere = new List<XmlAttributeSyntax>();

            foreach (var attribute in element.Attributes)
            {
                string prefix = attribute.NameNode.Prefix ?? string.Empty;
                string localName = attribute.NameNode.LocalName ?? string.Empty;

                if (prefix.Length == 0 && localName == "xmlns")
                {
                    // Default xmlns declaration (the library's IsNamespaceDeclaration is false
                    // for this form — it only flags the prefixed "xmlns:p" form — so this is
                    // detected by name instead).
                    prefixToUri[string.Empty] = attribute.Value; // closer element overrides
                }
                else if (prefix == "xmlns")
                {
                    prefixToUri[localName] = attribute.Value; // closer element overrides
                }
                else if (prefix.Length > 0 && localName == "Ignorable")
                {
                    // Might be mc:Ignorable, might be some other prefix's "Ignorable" attribute;
                    // resolved below against the table as it stands right after this element's
                    // own xmlns declarations (just merged above), i.e. this element + ancestors.
                    ignorableHere.Add(attribute);
                }
            }

            foreach (var attribute in ignorableHere)
            {
                string prefix = attribute.NameNode.Prefix ?? string.Empty;
                if (prefixToUri.TryGetValue(prefix, out var uri) && uri == UnoNamespaces.MarkupCompat)
                {
                    foreach (var token in (attribute.Value ?? string.Empty)
                                 .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (seenIgnorable.Add(token))
                        {
                            ignorable.Add(token);
                        }
                    }
                }
            }
        }

        return new XamlNamespaces(prefixToUri, ignorable);
    }

    /// <summary>Every element in the document, including the root, depth-first.</summary>
    public IEnumerable<IXmlElementSyntax> Descendants() => SyntaxNodeExtensions.Descendants(Root);
}
