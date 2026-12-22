using Microsoft.Language.Xml;
using UnoLsp.Features.Diagnostics;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.CodeActions;

/// <summary>
/// The quick fixes offered for the diagnostics this server publishes.
///
/// Pure and static, like every analyzer it sits on top of: a document in, a list of edits out,
/// nothing mutated and — the hard requirement — never an exception, at any request range, for any
/// text. A code-action request fires on every cursor move in a file with a squiggle, and a failed
/// one surfaces in VS Code as an error toast; "no fixes" is always the better failure.
///
/// <b>It recomputes the diagnostics itself</b> rather than trusting the ones the client sends back
/// in the request context. The client's copy can be a debounce tick behind the document, and an
/// edit computed against a stale span corrupts the file rather than fixing it. Recomputing costs
/// one analyzer pass over one document — the same pass the publisher already runs every 300 ms.
///
/// The composition below is deliberately identical to <c>DiagnosticsPublisher.Analyze</c>'s, and
/// is a re-spelling of it rather than a call to it for one structural reason: that method lives in
/// <c>UnoLsp.Server</c>, which REFERENCES this assembly, so calling it from here would close a
/// project reference cycle. <c>QuickFixProviderTests</c> pins the two together from the test
/// project (which references both): every code this provider offers a fix for must be a code
/// <c>DiagnosticsPublisher.Analyze</c> actually reported for the same document.
///
/// <b>What is fixable, and what deliberately is not.</b> Seven fixes, all of them repairs whose
/// right answer is unambiguous from the document alone:
///
/// <list type="bullet">
/// <item><c>UNO0201</c> — add the excluded-on-Windows prefix to <c>mc:Ignorable</c> (three
/// sub-cases, depending on what the root already declares).</item>
/// <item><c>UNO0202</c> — remove the included-on-Windows prefix from <c>mc:Ignorable</c>.</item>
/// <item><c>UNO0203</c> — rebind the included-on-Windows prefix to the presentation namespace.</item>
/// <item><c>UNO0002</c> — delete the duplicate attribute.</item>
/// <item><c>UNO0103</c> — change an invalid enum literal to the nearest real member.</item>
/// <item><c>UNO0102</c> — change an unknown property to the nearest real member.</item>
/// <item><c>UNO0001</c> — add the missing end tag, or rename the mismatched one.</item>
/// </list>
///
/// <c>UNO0003</c> (malformed markup extension), <c>UNO0101</c> (unknown element), <c>UNO0104</c>/
/// <c>UNO0105</c> (duplicate <c>x:Name</c>/<c>x:Key</c>) and <c>UNO0204</c> (unknown platform
/// token) get no fix: each of them has several plausible repairs and no way to choose between
/// them, and a wrong quick fix is worse than none — it silently rewrites the user's markup.
///
/// <b>A fix never trades one diagnostic for another of the same kind.</b> The
/// <c>mc:Ignorable</c> fixes refuse to add a token that is already listed or to bind a second
/// <c>xmlns:mc</c> over an existing one, and the member suggestions never propose a name the
/// element already carries (which would turn a <c>UNO0102</c> into a <c>UNO0002</c>).
/// </summary>
public static partial class QuickFixProvider
{
    private const string XmlnsPrefix = "xmlns";
    private const string IgnorableLocalName = "Ignorable";
    private const int MaxSuggestions = 3;
    private const int MaxEditDistance = 2;

    /// <summary>
    /// Every fix offered for the diagnostics of <paramref name="doc"/> that intersect
    /// <paramref name="requestRange"/>, in diagnostic order (and, for a diagnostic with several
    /// candidate repairs, best first). Never throws.
    /// </summary>
    public static IReadOnlyList<QuickFix> GetFixes(XamlDocument doc, ProjectContext? project, Span requestRange)
    {
        var fixes = new List<QuickFix>();
        if (doc is null)
        {
            return fixes;
        }

        try
        {
            foreach (var diagnostic in Analyze(doc, project))
            {
                if (!Intersects(diagnostic.Span, requestRange))
                {
                    continue;
                }

                try
                {
                    Offer(doc, project, diagnostic, fixes);
                }
                catch
                {
                    // One diagnostic whose surrounding tree turned out to be a shape this fix
                    // didn't anticipate must not cost the user every other fix in the range.
                }
            }
        }
        catch
        {
            // Whatever was collected before is still worth offering; see the class doc.
        }

        return fixes;
    }

    /// <summary>
    /// The same analyzer set, in the same order, that <c>DiagnosticsPublisher.Analyze</c>
    /// publishes — see the class doc for why this is spelled out here rather than called.
    /// </summary>
    private static IReadOnlyList<XamlDiagnostic> Analyze(XamlDocument doc, ProjectContext? project)
    {
        var diagnostics = new List<XamlDiagnostic>();
        diagnostics.AddRange(WellFormednessAnalyzer.Analyze(doc));
        diagnostics.AddRange(UnoConditionalAnalyzer.Analyze(doc));
        diagnostics.AddRange(MetadataAnalyzer.Analyze(doc, project));
        return diagnostics;
    }

    private static void Offer(
        XamlDocument doc, ProjectContext? project, XamlDiagnostic diagnostic, List<QuickFix> fixes)
    {
        switch (diagnostic.Code)
        {
            case "UNO0001":
                AddEndTagFix(doc, diagnostic, fixes);
                break;
            case "UNO0002":
                AddDuplicateAttributeFix(doc, diagnostic, fixes);
                break;
            case "UNO0102":
                AddMemberSuggestions(doc, project, diagnostic, fixes);
                break;
            case "UNO0103":
                AddEnumSuggestions(doc, project, diagnostic, fixes);
                break;
            case "UNO0201":
                AddIgnorableTokenFix(doc, diagnostic, fixes);
                break;
            case "UNO0202":
                AddIgnorableRemovalFix(doc, diagnostic, fixes);
                break;
            case "UNO0203":
                AddPresentationRebindFix(doc, diagnostic, fixes);
                break;
        }
    }

    // ---- UNO0201: the prefix is missing from mc:Ignorable ------------------------------------

    /// <summary>
    /// Three sub-cases, in the order they are tried, all targeting the ROOT element: an
    /// <c>mc:Ignorable</c> declared on an ancestor covers every redeclaration underneath it (see
    /// <see cref="XamlDocument.GetNamespaces"/>), so putting the token on the root fixes the
    /// diagnostic wherever the offending <c>xmlns</c> was declared, and is where every real Uno
    /// page keeps it anyway.
    ///
    /// <list type="number">
    /// <item>The root already has an <c>mc:Ignorable</c> — append the token to its value.</item>
    /// <item>The root binds a prefix to the markup-compatibility URI but has no
    /// <c>mc:Ignorable</c> — add the attribute, using THAT prefix (never the hardcoded "mc",
    /// which a document is free to bind elsewhere).</item>
    /// <item>Neither — add both the declaration and the attribute, on a prefix name that is
    /// actually free, so the edit can't collide with an existing <c>xmlns:mc</c> bound to some
    /// other vocabulary.</item>
    /// </list>
    /// </summary>
    private static void AddIgnorableTokenFix(XamlDocument doc, XamlDiagnostic diagnostic, List<QuickFix> fixes)
    {
        if (FindAttribute(doc, diagnostic.Span) is not { } located)
        {
            return;
        }

        string prefix = located.Attribute.NameNode?.LocalName ?? string.Empty;
        if (prefix.Length == 0 || doc.RootElement is not { } root)
        {
            return;
        }

        string title = $"Add '{prefix}' to mc:Ignorable";

        if (FindIgnorableAttribute(doc, root) is { } ignorable)
        {
            string value = ignorable.Value ?? string.Empty;
            if (Tokenize(value).Any(t => string.Equals(t.Text, prefix, StringComparison.Ordinal)))
            {
                return; // already listed here: adding it again would be a no-op duplicate
            }

            if (ignorable.ValueNode?.EndQuoteToken is not { } closingQuote)
            {
                return; // a truncated, mid-edit attribute: no safe place to append
            }

            string appended = value.Length == 0 || char.IsWhiteSpace(value[^1]) ? prefix : " " + prefix;
            Add(fixes, title, "UNO0201", new TextChange(new Span(closingQuote.Span.Start, 0), appended), preferred: true);
            return;
        }

        int insertAt = AttributeInsertionPoint(root);
        if (insertAt < 0)
        {
            return;
        }

        string inserted;
        if (MarkupCompatPrefixOn(root) is { } declared)
        {
            inserted = $" {declared}:{IgnorableLocalName}=\"{prefix}\"";
        }
        else
        {
            string free = FreePrefix(root);
            inserted =
                $" {XmlnsPrefix}:{free}=\"{UnoNamespaces.MarkupCompat}\" {free}:{IgnorableLocalName}=\"{prefix}\"";
        }

        Add(fixes, title, "UNO0201", new TextChange(new Span(insertAt, 0), inserted), preferred: true);
    }

    // ---- UNO0202: the prefix must NOT be in mc:Ignorable --------------------------------------

    /// <summary>
    /// Removes the token from every <c>mc:Ignorable</c> on the declaring element's ancestor chain
    /// that lists it — not just the nearest one. The prefix is ignorable if ANY of them names it,
    /// so removing one and leaving another would leave the diagnostic exactly where it was.
    /// An attribute whose list empties out is removed whole, together with the whitespace that
    /// separated it from the previous attribute.
    /// </summary>
    private static void AddIgnorableRemovalFix(XamlDocument doc, XamlDiagnostic diagnostic, List<QuickFix> fixes)
    {
        if (FindAttribute(doc, diagnostic.Span) is not { } located)
        {
            return;
        }

        var (element, attribute) = located;
        string prefix = attribute.NameNode?.LocalName ?? string.Empty;
        if (prefix.Length == 0)
        {
            return;
        }

        var changes = new List<TextChange>();
        for (IXmlElementSyntax? scope = element; scope is not null; scope = scope.Parent)
        {
            if (FindIgnorableAttribute(doc, scope) is { } ignorable &&
                RemoveTokenFrom(doc, ignorable, prefix) is { } change)
            {
                changes.Add(change);
            }
        }

        if (changes.Count == 0)
        {
            return;
        }

        changes.Sort((a, b) => a.Span.Start.CompareTo(b.Span.Start));
        fixes.Add(new QuickFix($"Remove '{prefix}' from mc:Ignorable", "UNO0202", changes));
    }

    private static TextChange? RemoveTokenFrom(XamlDocument doc, XmlAttributeSyntax ignorable, string token)
    {
        string value = ignorable.Value ?? string.Empty;
        var tokens = Tokenize(value);
        int index = tokens.FindIndex(t => string.Equals(t.Text, token, StringComparison.Ordinal));
        if (index < 0)
        {
            return null;
        }

        if (tokens.Count == 1)
        {
            // The list would empty out; an mc:Ignorable="" is legal but pointless, so the whole
            // attribute goes, along with the whitespace that separated it from its neighbour.
            int start = ignorable.Span.Start;
            while (start > 0 && char.IsWhiteSpace(doc.Text[start - 1]))
            {
                start--;
            }

            return new TextChange(new Span(start, ignorable.Span.End - start), string.Empty);
        }

        if (ignorable.ValueNode?.StartQuoteToken is not { } openingQuote)
        {
            return null;
        }

        int from = tokens[index].Start;
        int to = from + tokens[index].Text.Length;

        // Swallow one side's separator so the remaining tokens stay single-space separated:
        // the preceding whitespace when there is any, otherwise the following.
        if (from > 0)
        {
            while (from > 0 && char.IsWhiteSpace(value[from - 1]))
            {
                from--;
            }
        }
        else
        {
            while (to < value.Length && char.IsWhiteSpace(value[to]))
            {
                to++;
            }
        }

        int contentStart = openingQuote.Span.End;
        return new TextChange(new Span(contentStart + from, to - from), string.Empty);
    }

    // ---- UNO0203: the prefix must resolve to the presentation namespace ------------------------

    private static void AddPresentationRebindFix(XamlDocument doc, XamlDiagnostic diagnostic, List<QuickFix> fixes)
    {
        if (FindAttribute(doc, diagnostic.Span) is not { } located)
        {
            return;
        }

        var attribute = located.Attribute;
        string prefix = attribute.NameNode?.LocalName ?? string.Empty;
        if (prefix.Length == 0 || ValueContentSpan(attribute) is not { } content)
        {
            return;
        }

        Add(
            fixes,
            $"Bind '{prefix}' to the presentation namespace",
            "UNO0203",
            new TextChange(content, UnoNamespaces.Presentation));
    }

    // ---- UNO0002: duplicate attribute ----------------------------------------------------------

    private static void AddDuplicateAttributeFix(XamlDocument doc, XamlDiagnostic diagnostic, List<QuickFix> fixes)
    {
        if (FindAttribute(doc, diagnostic.Span) is not { } located)
        {
            return;
        }

        var attribute = located.Attribute;
        string name = attribute.Name ?? string.Empty;
        if (name.Length == 0)
        {
            return;
        }

        // The diagnostic always sits on the SECOND occurrence (WellFormednessAnalyzer flags every
        // occurrence after the first), so deleting the attribute under it keeps the one the author
        // wrote first — the same thing the XAML compiler would have used.
        int start = attribute.Span.Start;
        while (start > 0 && char.IsWhiteSpace(doc.Text[start - 1]))
        {
            start--;
        }

        Add(
            fixes,
            $"Remove duplicate '{name}'",
            "UNO0002",
            new TextChange(new Span(start, attribute.Span.End - start), string.Empty));
    }

    // ---- UNO0001: end tags ---------------------------------------------------------------------

    /// <summary>
    /// Two shapes behind one code. A genuinely MISSING end tag comes back from the tolerant parser
    /// as a zero-width synthetic node sitting exactly where the element's content ran out, which is
    /// precisely where the closing tag belongs — so the fix is a pure insertion at that offset. A
    /// MISMATCHED one (<c>&lt;Grid&gt;...&lt;/Grod&gt;</c>) is a rename of the end tag's name token.
    ///
    /// Best-effort by design: an element whose start tag has no name at all (a half-typed
    /// <c>&lt;</c>) offers nothing rather than guessing.
    /// </summary>
    private static void AddEndTagFix(XamlDocument doc, XamlDiagnostic diagnostic, List<QuickFix> fixes)
    {
        if (FindElementByStartName(doc, diagnostic.Span) is not { } paired)
        {
            return;
        }

        string startName = paired.StartTag?.Name ?? paired.Name ?? string.Empty;
        if (startName.Length == 0)
        {
            return;
        }

        var endTag = paired.EndTag;
        if (endTag is null || endTag.Width == 0)
        {
            int insertAt = endTag?.Span.Start ?? paired.Span.End;
            if (insertAt < 0 || insertAt > doc.Text.Length)
            {
                return;
            }

            Add(
                fixes,
                $"Add closing tag </{startName}>",
                "UNO0001",
                new TextChange(new Span(insertAt, 0), $"</{startName}>"));
            return;
        }

        if (endTag.NameNode is not { } endName)
        {
            return;
        }

        Add(
            fixes,
            $"Rename closing tag to </{startName}>",
            "UNO0001",
            new TextChange(new Span(endName.Span.Start, endName.Span.Length), startName));
    }

    // ---- shared plumbing -----------------------------------------------------------------------

    private static void Add(List<QuickFix> fixes, string title, string code, TextChange change, bool preferred = false) =>
        fixes.Add(new QuickFix(title, code, new[] { change }, preferred));

    private static bool Intersects(Span span, Span range) => span.Start <= range.End && range.Start <= span.End;

    /// <summary>The attribute whose span encloses <paramref name="span"/>. Every attribute-scoped
    /// diagnostic reports either the attribute's own span, its name span or its value span, all
    /// three of which are inside it — and attributes never overlap, so the first hit is the
    /// only hit.</summary>
    private static (IXmlElementSyntax Element, XmlAttributeSyntax Attribute)? FindAttribute(XamlDocument doc, Span span)
    {
        foreach (var element in doc.Descendants())
        {
            foreach (var attribute in element.Attributes)
            {
                var attributeSpan = attribute.Span;
                if (attributeSpan.Start <= span.Start && span.End <= attributeSpan.End)
                {
                    return (element, attribute);
                }
            }
        }

        return null;
    }

    /// <summary>The paired element whose START TAG NAME occupies exactly
    /// <paramref name="span"/> — the span <c>WellFormednessAnalyzer</c> reports UNO0001 on.</summary>
    private static XmlElementSyntax? FindElementByStartName(XamlDocument doc, Span span)
    {
        foreach (var element in doc.Descendants())
        {
            if (element is XmlElementSyntax paired &&
                paired.StartTag?.NameNode is { } nameNode &&
                nameNode.Span.Start == span.Start &&
                nameNode.Span.Length == span.Length)
            {
                return paired;
            }
        }

        return null;
    }

    /// <summary>The element's own <c>mc:Ignorable</c> — an attribute named "Ignorable" whose
    /// prefix resolves to the markup-compatibility URI through this document's declarations, which
    /// is exactly the rule <see cref="XamlDocument.GetNamespaces"/> applies. Never the hardcoded
    /// literal "mc".</summary>
    private static XmlAttributeSyntax? FindIgnorableAttribute(XamlDocument doc, IXmlElementSyntax element)
    {
        XamlNamespaces? namespaces = null;

        foreach (var attribute in element.Attributes)
        {
            string prefix = attribute.NameNode?.Prefix ?? string.Empty;
            if (prefix.Length == 0 || (attribute.NameNode?.LocalName ?? string.Empty) != IgnorableLocalName)
            {
                continue;
            }

            namespaces ??= doc.GetNamespaces(element);
            if (namespaces.UriFor(prefix) == UnoNamespaces.MarkupCompat)
            {
                return attribute;
            }
        }

        return null;
    }

    /// <summary>The prefix this element binds to the markup-compatibility URI, or null.</summary>
    private static string? MarkupCompatPrefixOn(IXmlElementSyntax element)
    {
        foreach (var attribute in element.Attributes)
        {
            if ((attribute.NameNode?.Prefix ?? string.Empty) == XmlnsPrefix &&
                string.Equals(attribute.Value, UnoNamespaces.MarkupCompat, StringComparison.Ordinal))
            {
                return attribute.NameNode?.LocalName;
            }
        }

        return null;
    }

    /// <summary>"mc", or "mc1"/"mc2"/... when the element already binds that name to something
    /// else — a second <c>xmlns:mc</c> on one element is a duplicate attribute, which would just
    /// trade this diagnostic for a UNO0002.</summary>
    private static string FreePrefix(IXmlElementSyntax element)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in element.Attributes)
        {
            if ((attribute.NameNode?.Prefix ?? string.Empty) == XmlnsPrefix &&
                attribute.NameNode?.LocalName is { Length: > 0 } localName)
            {
                taken.Add(localName);
            }
        }

        if (!taken.Contains("mc"))
        {
            return "mc";
        }

        for (int i = 1; ; i++)
        {
            string candidate = "mc" + i.ToString();
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Where a new attribute goes on <paramref name="element"/>'s start tag: right after
    /// the last existing attribute (the caller supplies the separating space), or after the element
    /// name when there are none. -1 when neither can be located.</summary>
    private static int AttributeInsertionPoint(IXmlElementSyntax element)
    {
        XmlAttributeSyntax? last = null;
        foreach (var attribute in element.Attributes)
        {
            last = attribute;
        }

        if (last is not null)
        {
            return last.Span.End;
        }

        return element.NameNode is { } nameNode ? nameNode.Span.End : -1;
    }

    /// <summary>The attribute value's text strictly between its quotes, in document coordinates —
    /// the same span the analyzers report value-scoped diagnostics on. Null when a quote token is
    /// missing (a truncated, mid-edit attribute), where there is nothing safe to replace.</summary>
    internal static Span? ValueContentSpan(XmlAttributeSyntax attribute)
    {
        if (attribute.ValueNode is not { } valueNode ||
            valueNode.StartQuoteToken is not { } start ||
            valueNode.EndQuoteToken is not { } end)
        {
            return null;
        }

        int from = start.Span.End;
        int to = end.Span.Start;
        return to < from ? null : new Span(from, to - from);
    }

    /// <summary>The whitespace-delimited tokens of an <c>mc:Ignorable</c> value, with their offsets
    /// within that value — the same split <see cref="XamlDocument.GetNamespaces"/> does, but
    /// keeping the positions this file needs to edit one token out of the list.</summary>
    private static List<(string Text, int Start)> Tokenize(string value)
    {
        var tokens = new List<(string Text, int Start)>();
        int index = 0;
        while (index < value.Length)
        {
            while (index < value.Length && char.IsWhiteSpace(value[index]))
            {
                index++;
            }

            int start = index;
            while (index < value.Length && !char.IsWhiteSpace(value[index]))
            {
                index++;
            }

            if (index > start)
            {
                tokens.Add((value[start..index], start));
            }
        }

        return tokens;
    }
}
