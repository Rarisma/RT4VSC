using Microsoft.Language.Xml;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Diagnostics;

/// <summary>
/// The Uno platform-conditional namespace rules - the headline check this whole extension exists
/// for. Uno's conditional XAML works by declaring one xmlns prefix per platform and letting the
/// Windows XAML compiler either process or ignore the markup behind it:
///
/// <code>
/// xmlns:win="http://schemas.microsoft.com/winfx/2006/xaml/presentation"  &lt;- processed on Windows
/// xmlns:android="http://uno.ui/android"                                  &lt;- ignored on Windows
/// mc:Ignorable="android"
/// </code>
///
/// Get either half wrong and the failure is silent and platform-specific: markup vanishes on one
/// target, or the XAML compiler rejects the file outright. The four rules here:
///
/// <list type="bullet">
/// <item><c>UNO0201</c> (Error) - an excluded-on-Windows prefix (android, ios, wasm, macos, skia,
/// netstdref, not_win) is declared but not listed in <c>mc:Ignorable</c>. The Windows XAML parser
/// has no idea what that namespace is and will fail on the document.</item>
/// <item><c>UNO0202</c> (Error) - an included-on-Windows prefix (win, not_android, not_ios,
/// not_wasm, not_macos, not_skia, not_netstdref) IS listed in <c>mc:Ignorable</c>. Ignorable
/// markup is stripped everywhere, so that platform's markup silently disappears from every
/// target.</item>
/// <item><c>UNO0203</c> (Error) - an included-on-Windows prefix is mapped to something other than
/// the presentation namespace. It has to resolve to real WinUI types for the Windows compiler to
/// process it.</item>
/// <item><c>UNO0204</c> (Hint) - a "http://uno.ui/..." URI whose platform token is not one this
/// analyzer knows. Usually a typo ("http://uno.ui/andriod"); a hint rather than an error because
/// Uno may gain platforms this table has not caught up with.</item>
/// </list>
///
/// Pure and static like <see cref="WellFormednessAnalyzer"/>, and - unlike
/// <see cref="MetadataAnalyzer"/> - needing NO project context at all: every one of these rules is
/// decided from the document's own xmlns and <c>mc:Ignorable</c> declarations, so they fire on the
/// very first keystroke of a brand new file, before any restore or workspace scan has happened.
///
/// <b>Judged at the DECLARATION, not at usage.</b> Each rule fires once per offending xmlns
/// declaration - on that declaration's own span - no matter how many (or how few) elements and
/// attributes actually use the prefix. A prefix declared and never used still needs its
/// <c>mc:Ignorable</c> entry, because Uno's rule is about what the declaration means to the
/// Windows XAML parser, not about what the document does with it.
///
/// <b>Keyed on the PREFIX NAME.</b> "android" is a conditional prefix because Uno's conditional
/// tables say so, the same way UNO0203 can call a "win" prefix's URI wrong: the platform identity
/// lives in the prefix, and the URI is the thing being judged against it.
/// </summary>
public static class UnoConditionalAnalyzer
{
    private const string XmlnsPrefix = "xmlns";

    public static IReadOnlyList<XamlDiagnostic> Analyze(XamlDocument doc)
    {
        var diagnostics = new List<XamlDiagnostic>();
        if (doc is null)
        {
            return diagnostics;
        }

        // Uno's platform-conditional XAML is a WinUI/Uno feature. In an Avalonia document a prefix
        // that happens to be called "macos" or "android" is just a prefix (Avalonia has
        // OnPlatform for that job), so none of these rules apply.
        if (XamlDialects.Of(doc) == XamlDialect.Avalonia)
        {
            return diagnostics;
        }

        try
        {
            // Descendants() also yields property-element nodes (Grid.RowDefinitions); they can
            // carry xmlns declarations like any other element, and a declaration on one is judged
            // exactly the same way, so no filtering by '.' is needed here.
            foreach (var element in doc.Descendants())
            {
                // Only computed for elements that actually declare something - GetNamespaces walks
                // to the root, and most elements in a document declare no namespace at all.
                XamlNamespaces? namespaces = null;

                foreach (var attribute in element.Attributes)
                {
                    string prefix = attribute.NameNode?.Prefix ?? string.Empty;
                    string localName = attribute.NameNode?.LocalName ?? string.Empty;

                    bool isPrefixedDeclaration = prefix == XmlnsPrefix && localName.Length > 0;
                    bool isDefaultDeclaration = prefix.Length == 0 && localName == XmlnsPrefix;
                    if (!isPrefixedDeclaration && !isDefaultDeclaration)
                    {
                        continue;
                    }

                    namespaces ??= doc.GetNamespaces(element);

                    Check(
                        attribute,
                        declaredPrefix: isPrefixedDeclaration ? localName : string.Empty,
                        uri: attribute.Value ?? string.Empty,
                        namespaces,
                        diagnostics);
                }
            }
        }
        catch
        {
            // Whatever was found before an unanticipated tree shape tripped this up is still
            // worth publishing; a diagnostics pass must never take a request (or the server) down.
        }

        return diagnostics;
    }

    private static void Check(
        XmlAttributeSyntax attribute,
        string declaredPrefix,
        string uri,
        XamlNamespaces namespaces,
        List<XamlDiagnostic> diagnostics)
    {
        // The mc:Ignorable list in scope AT THE DECLARATION SITE. GetNamespaces resolves
        // each mc:Ignorable against the namespace table as it stood at that attribute's own
        // element, so a descendant re-binding "mc" cannot retroactively change what an ancestor's
        // Ignorable meant - and an ancestor's Ignorable does cover a redeclaration underneath it.
        bool ignorable = declaredPrefix.Length > 0 && namespaces.IgnorablePrefixes.Contains(declaredPrefix);

        if (UnoNamespaces.IsExcludedOnWindowsPrefix(declaredPrefix) && !ignorable)
        {
            diagnostics.Add(new XamlDiagnostic(
                ToSpan(attribute.Span),
                "UNO0201",
                $"Conditional prefix '{declaredPrefix}' is excluded on Windows and must be listed in " +
                $"mc:Ignorable, or the Windows XAML compiler will fail on this document. " +
                $"Add '{declaredPrefix}' to mc:Ignorable.",
                XamlDiagnosticSeverity.Error));
        }

        if (UnoNamespaces.IsIncludedOnWindowsPrefix(declaredPrefix))
        {
            if (ignorable)
            {
                diagnostics.Add(new XamlDiagnostic(
                    ToSpan(attribute.Span),
                    "UNO0202",
                    $"Conditional prefix '{declaredPrefix}' is included on Windows and must NOT be listed " +
                    $"in mc:Ignorable - ignorable markup is stripped on every platform, so this markup " +
                    $"would silently disappear everywhere.",
                    XamlDiagnosticSeverity.Error));
            }

            if (!string.Equals(uri, UnoNamespaces.Presentation, StringComparison.Ordinal))
            {
                diagnostics.Add(new XamlDiagnostic(
                    ToSpan(attribute.Span),
                    "UNO0203",
                    $"Conditional prefix '{declaredPrefix}' is included on Windows and must be declared as " +
                    $"'{UnoNamespaces.Presentation}', not '{uri}'.",
                    XamlDiagnosticSeverity.Error));
            }
        }

        if (UnoNamespaces.PlatformTokenFrom(uri) is { } token && !UnoNamespaces.IsKnownPlatformToken(token))
        {
            diagnostics.Add(new XamlDiagnostic(
                ValueSpan(attribute),
                "UNO0204",
                $"'{token}' is not a known Uno platform. Expected one of: android, ios, wasm, macos, skia, " +
                $"netstdref, win, not_android, not_ios, not_wasm, not_macos, not_skia, not_netstdref, not_win.",
                XamlDiagnosticSeverity.Hint));
        }
    }

    /// <summary>The attribute value's text, strictly between its quotes - the same content span
    /// <see cref="WellFormednessAnalyzer"/> uses for markup-extension errors. Falls back to the
    /// whole value node when a quote token is missing (a truncated, mid-edit declaration).</summary>
    private static Span ValueSpan(XmlAttributeSyntax attribute)
    {
        var valueNode = attribute.ValueNode;
        if (valueNode is null)
        {
            return ToSpan(attribute.Span);
        }

        int start = valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
        int end = valueNode.EndQuoteToken?.Span.Start ?? valueNode.Span.End;
        return new Span(start, Math.Max(0, end - start));
    }

    private static Span ToSpan(TextSpan span) => new(span.Start, span.Length);
}
