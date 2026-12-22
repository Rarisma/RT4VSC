using System.Globalization;
using Microsoft.Language.Xml;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Colors;

/// <summary>An 8-bit-per-channel RGBA color, alpha last (the in-memory shape; XAML's own
/// <c>#ARGB</c>/<c>#AARRGGBB</c> spelling puts alpha FIRST - see <see cref="ColorSyntax.HexRgba"/>).</summary>
public readonly record struct RgbaColor(byte R, byte G, byte B, byte A);

/// <summary>The literal spelling a color was (or should be) written in.</summary>
public enum ColorSyntax
{
    HexRgb,     // #RGB or #RRGGBB - opaque, no alpha in the literal
    HexRgba,    // #ARGB or #AARRGGBB - alpha FIRST, per XAML (not CSS's alpha-last convention)
    NamedColor, // a named color, e.g. "Red" - case-insensitive on input, canonical on output
}

/// <summary>One recognized color literal: the span of the literal text itself (no surrounding
/// quotes), its decoded value, and the syntax it was written in.</summary>
public sealed record ColorOccurrence(Span Span, RgbaColor Color, ColorSyntax Syntax);

/// <summary>
/// Finds every color literal in a XAML document worth showing an inline swatch (and, on click, a
/// color picker) for - the pure half of <c>textDocument/documentColor</c> /
/// <c>textDocument/colorPresentation</c>. <see cref="UnoLsp.Server.DocumentColorHandler"/> and
/// <c>ColorPresentationHandler</c> are thin adapters over <see cref="Extract"/> and
/// <see cref="Presentations"/> respectively, exactly the split <c>HoverBuilder</c> and
/// <c>MetadataAnalyzer</c> already use.
///
/// A literal is recognized in four places:
/// <list type="number">
/// <item>An attribute value (never a markup extension) whose member resolves - via the project's
/// catalog, instance or attached - to a <c>Brush</c>-derived type or a <c>Color</c> type.</item>
/// <item>Without a project, or when the member doesn't resolve at all: a name heuristic on the
/// attribute's own local name (<c>Background</c>/<c>Foreground</c>/<c>Fill</c>/<c>Stroke</c>/
/// <c>Brush</c>/<c>Color</c>/<c>BorderBrush</c>), so a brand-new file still gets swatches before a
/// restore ever completes. A member that DOES resolve, to something that isn't color-like (e.g.
/// <c>TextBlock.Text</c>), is authoritative and short-circuits this fallback - "resolves to a
/// non-color type" is a different, stronger fact than "doesn't resolve at all", and the heuristic
/// must never override it.</item>
/// <item><c>&lt;Color x:Key="..."&gt;#FF112233&lt;/Color&gt;</c> element text content (a
/// <c>SolidColorBrush</c>'s <c>Color="..."</c> attribute is already covered by 1/2 above).</item>
/// <item><c>&lt;Setter Property="Background" Value="Red"/&gt;</c>: the same name heuristic applied
/// to <c>Property</c>'s value rather than the attribute's own name.</item>
/// </list>
///
/// Never decorates inside a markup extension (<c>{...}</c>) - <see cref="MarkupExtensionParser.IsMarkupExtension"/>
/// gates every literal this class looks at. Never throws: <see cref="Extract"/> catches broadly and
/// answers with an empty list, the same silence-over-noise posture as every other feature here - a
/// missing swatch is a nuisance, a wrong one is actively misleading.
/// </summary>
public static class ColorExtractor
{
    private static readonly string[] HeuristicSuffixes =
    {
        "Background", "Foreground", "Fill", "Stroke", "Brush", "Color", "BorderBrush",
    };

    private const string WinUiBrush = "Microsoft.UI.Xaml.Media.Brush";
    private const string WinUiSolidColorBrush = "Microsoft.UI.Xaml.Media.SolidColorBrush";
    private const string LegacyBrush = "Windows.UI.Xaml.Media.Brush";
    private const string LegacySolidColorBrush = "Windows.UI.Xaml.Media.SolidColorBrush";
    private const string WinUiColor = "Microsoft.UI.Color";
    private const string LegacyColor = "Windows.UI.Color";
    private const string LegacyMediaNamespace = "Windows.UI.Xaml.Media";

    // Avalonia: brush-typed properties are declared as the IBrush interface (so a DerivesFrom walk
    // can never reach them); Brush is the class base, Color the struct.
    private const string AvaloniaBrushInterface = "Avalonia.Media.IBrush";
    private const string AvaloniaBrush = "Avalonia.Media.Brush";
    private const string AvaloniaSolidColorBrush = "Avalonia.Media.SolidColorBrush";
    private const string AvaloniaColor = "Avalonia.Media.Color";

    /// <param name="project">The document's project context, or null when the workspace hasn't
    /// finished indexing (or the document sits outside every known project) - see the class doc
    /// comment's rule 2 for how that degrades attribute recognition.</param>
    public static IReadOnlyList<ColorOccurrence> Extract(XamlDocument doc, ProjectContext? project)
    {
        try
        {
            if (doc is null)
            {
                return Array.Empty<ColorOccurrence>();
            }

            var occurrences = new List<ColorOccurrence>();

            foreach (var element in doc.Descendants())
            {
                CollectAttributes(doc, element, project, occurrences);
                CollectSetterValue(doc, element, occurrences);
                CollectColorElementText(doc, element, occurrences);
            }

            // Document order. List<T>.Sort is not stable; LINQ's OrderBy is - preserved here
            // mainly so two literals that happen to share a start offset (never in practice, but
            // never say never) come out in a deterministic, discovery-order-preserving sequence.
            return occurrences.OrderBy(o => o.Span.Start).ToList();
        }
        catch
        {
            // A documentColor request fires on every keystroke's redraw; a failed one is a
            // vanished swatch, never an error toast. See HoverBuilder.Build for the same posture.
            return Array.Empty<ColorOccurrence>();
        }
    }

    /// <summary>
    /// The presentations <c>textDocument/colorPresentation</c> offers for <paramref name="color"/>:
    /// up to three strings - <c>#RRGGBB</c>, <c>#AARRGGBB</c>, and (only when an exact named match
    /// exists) the canonical name - with whichever spelling matches <paramref name="original"/>
    /// sorted first. <see cref="Enumerable.OrderBy{TSource,TKey}(IEnumerable{TSource},Func{TSource,TKey})"/>
    /// is stable, so ties (every entry that ISN'T the original syntax, including every entry when
    /// none matches - e.g. <paramref name="original"/> was <see cref="ColorSyntax.NamedColor"/> but
    /// the edited color no longer matches any name) keep their natural
    /// hex-then-hex-with-alpha-then-name relative order.
    /// </summary>
    public static IReadOnlyList<string> Presentations(RgbaColor color, ColorSyntax original)
    {
        string hexRgb = "#" + Hex2(color.R) + Hex2(color.G) + Hex2(color.B);
        string hexRgba = "#" + Hex2(color.A) + Hex2(color.R) + Hex2(color.G) + Hex2(color.B);

        var candidates = new List<(ColorSyntax Syntax, string Text)>
        {
            (ColorSyntax.HexRgb, hexRgb),
            (ColorSyntax.HexRgba, hexRgba),
        };

        if (NamedColors.ByColor.TryGetValue(color, out var name))
        {
            candidates.Add((ColorSyntax.NamedColor, name));
        }

        return candidates
            .OrderBy(c => c.Syntax == original ? 0 : 1)
            .Select(c => c.Text)
            .ToList();
    }

    /// <summary>
    /// Parses one XAML color literal (no surrounding quotes): <c>#RGB</c>, <c>#RRGGBB</c>,
    /// <c>#ARGB</c>, <c>#AARRGGBB</c> (hex digits case-insensitive, alpha spelled FIRST in the
    /// short/long ARGB forms - the XAML convention, not CSS's alpha-last one), or a named color
    /// (case-insensitive; see <see cref="NamedColors"/>). Anything else - wrong length, a non-hex
    /// character, an unknown name, null/empty/whitespace-only text - is false with both out
    /// parameters left at their default. Never throws.
    /// </summary>
    public static bool TryParse(string? literal, out RgbaColor color, out ColorSyntax syntax)
    {
        color = default;
        syntax = default;

        if (string.IsNullOrWhiteSpace(literal))
        {
            return false;
        }

        string text = literal.Trim();

        if (text[0] == '#')
        {
            return TryParseHex(text.AsSpan(1), out color, out syntax);
        }

        if (NamedColors.ByName.TryGetValue(text, out var named))
        {
            color = named;
            syntax = ColorSyntax.NamedColor;
            return true;
        }

        return false;
    }

    private static bool TryParseHex(ReadOnlySpan<char> hex, out RgbaColor color, out ColorSyntax syntax)
    {
        color = default;
        syntax = default;

        switch (hex.Length)
        {
            case 3: // RGB, opaque
                if (TryNibble(hex[0], out var r3) && TryNibble(hex[1], out var g3) && TryNibble(hex[2], out var b3))
                {
                    color = new RgbaColor(r3, g3, b3, 0xFF);
                    syntax = ColorSyntax.HexRgb;
                    return true;
                }

                return false;

            case 6: // RRGGBB, opaque
                if (TryByte(hex, 0, out var r6) && TryByte(hex, 2, out var g6) && TryByte(hex, 4, out var b6))
                {
                    color = new RgbaColor(r6, g6, b6, 0xFF);
                    syntax = ColorSyntax.HexRgb;
                    return true;
                }

                return false;

            case 4: // ARGB - alpha first
                if (TryNibble(hex[0], out var a4) && TryNibble(hex[1], out var r4) &&
                    TryNibble(hex[2], out var g4) && TryNibble(hex[3], out var b4))
                {
                    color = new RgbaColor(r4, g4, b4, a4);
                    syntax = ColorSyntax.HexRgba;
                    return true;
                }

                return false;

            case 8: // AARRGGBB - alpha first
                if (TryByte(hex, 0, out var a8) && TryByte(hex, 2, out var r8) &&
                    TryByte(hex, 4, out var g8) && TryByte(hex, 6, out var b8))
                {
                    color = new RgbaColor(r8, g8, b8, a8);
                    syntax = ColorSyntax.HexRgba;
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    // A single hex digit, doubled (the short #RGB/#ARGB form's "F" means "FF", not "F0").
    private static bool TryNibble(char c, out byte value)
    {
        int v = HexDigit(c);
        if (v < 0)
        {
            value = 0;
            return false;
        }

        value = (byte)(v * 17); // v * 0x11: 0xF -> 0xFF
        return true;
    }

    private static bool TryByte(ReadOnlySpan<char> hex, int index, out byte value)
    {
        int hi = HexDigit(hex[index]);
        int lo = HexDigit(hex[index + 1]);
        if (hi < 0 || lo < 0)
        {
            value = 0;
            return false;
        }

        value = (byte)((hi << 4) | lo);
        return true;
    }

    private static int HexDigit(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    private static string Hex2(byte b) => b.ToString("X2", CultureInfo.InvariantCulture);

    // ---- Rule 1/2: attribute values -----------------------------------------------------------

    private static void CollectAttributes(
        XamlDocument doc, IXmlElementSyntax element, ProjectContext? project, List<ColorOccurrence> occurrences)
    {
        foreach (var attribute in element.Attributes)
        {
            if (attribute.NameNode is not { } nameNode)
            {
                continue;
            }

            string prefix = nameNode.Prefix ?? string.Empty;
            string localName = nameNode.LocalName ?? string.Empty;
            if (localName.Length == 0 || prefix == "xmlns" || (prefix.Length == 0 && localName == "xmlns"))
            {
                continue;
            }

            string value = attribute.Value ?? string.Empty;
            if (value.Length == 0 || MarkupExtensionParser.IsMarkupExtension(value))
            {
                continue;
            }

            bool decorate;
            if (project is not null && ResolveMemberTypeFullName(doc, element, attribute, project) is { } memberType)
            {
                // A member that resolves is authoritative, either way - see the class doc
                // comment's rule 2.
                decorate = IsColorLikeType(memberType, project);
            }
            else
            {
                decorate = MatchesHeuristicSuffix(localName);
            }

            if (decorate && TryParse(value, out var color, out var syntax))
            {
                occurrences.Add(new ColorOccurrence(ValueSpan(attribute, doc.Text), color, syntax));
            }
        }
    }

    /// <summary>The verbatim <see cref="XamlMemberInfo.TypeFullName"/> of the member
    /// <paramref name="attribute"/> names - instance or attached, exactly like
    /// <c>HoverBuilder.ForAttribute</c> resolves it - or null when it names no known member (an
    /// x:/mc: directive, an unresolvable prefix, an unknown owner, or an unknown property).</summary>
    private static string? ResolveMemberTypeFullName(
        XamlDocument doc, IXmlElementSyntax element, XmlAttributeSyntax attribute, ProjectContext project)
    {
        string prefix = attribute.NameNode?.Prefix ?? string.Empty;
        string localName = attribute.NameNode?.LocalName ?? string.Empty;

        var namespaces = doc.GetNamespaces(element);
        string? uri = namespaces.UriFor(prefix);

        if (uri is null || uri == UnoNamespaces.Xaml || uri == UnoNamespaces.MarkupCompat)
        {
            return null;
        }

        int dot = localName.LastIndexOf('.');
        if (dot > 0)
        {
            var owner = project.ResolveXmlNamespace(uri).FirstOrDefault(t => t.Name == localName[..dot]);
            var attached = owner is null
                ? null
                : MembersOf(project, owner).FirstOrDefault(m => m.Name == localName[(dot + 1)..] && (m.IsAttached || m.IsAlsoAttached));
            return attached?.TypeFullName;
        }

        if (prefix.Length > 0)
        {
            return null; // the only prefixed member spelling in XAML is "prefix:Owner.Name"
        }

        string elementPrefix = element.NameNode?.Prefix ?? string.Empty;
        string? elementUri = namespaces.UriFor(elementPrefix);
        var type = elementUri is null
            ? null
            : project.ResolveXmlNamespace(elementUri).FirstOrDefault(t => t.Name == (element.NameNode?.LocalName ?? string.Empty));

        var member = type is null ? null : MembersOf(project, type).FirstOrDefault(m => m.Name == localName);
        return member?.TypeFullName;
    }

    private static IEnumerable<XamlMemberInfo> MembersOf(ProjectContext project, XamlTypeInfo type) =>
        project.Assemblies is { } catalog ? catalog.AllMembers(type) : type.Members;

    /// <summary>Whether <paramref name="typeFullName"/> is a <c>Brush</c>-derived type or a
    /// <c>Color</c> type per the class doc comment's rule 1.</summary>
    private static bool IsColorLikeType(string typeFullName, ProjectContext project)
    {
        string t = typeFullName.EndsWith('?') ? typeFullName[..^1] : typeFullName;

        if (t is WinUiBrush or WinUiSolidColorBrush or LegacyBrush or LegacySolidColorBrush or WinUiColor or LegacyColor
            or AvaloniaBrushInterface or AvaloniaBrush or AvaloniaSolidColorBrush or AvaloniaColor)
        {
            return true;
        }

        // Legacy wildcard: any Windows.UI.Xaml.Media.*Brush type, by name alone (no catalog
        // lookup needed - this namespace only ever holds brush-and-friends types).
        int lastDot = t.LastIndexOf('.');
        string ns = lastDot >= 0 ? t[..lastDot] : string.Empty;
        string simple = lastDot >= 0 ? t[(lastDot + 1)..] : t;
        if (ns == LegacyMediaNamespace && simple.EndsWith("Brush", StringComparison.Ordinal))
        {
            return true;
        }

        var catalog = project.Assemblies;
        if (catalog is null)
        {
            return false;
        }

        var memberType = catalog.GetType(t);
        if (memberType is null)
        {
            return false;
        }

        return catalog.DerivesFrom(memberType, WinUiBrush) || catalog.DerivesFrom(memberType, LegacyBrush) ||
               catalog.DerivesFrom(memberType, AvaloniaBrush);
    }

    private static bool MatchesHeuristicSuffix(string localName)
    {
        int dot = localName.LastIndexOf('.');
        string name = dot >= 0 ? localName[(dot + 1)..] : localName;
        return HeuristicSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.Ordinal));
    }

    /// <summary>
    /// The span of the color LITERAL inside <paramref name="attribute"/>'s value: strictly
    /// between the quotes (identical to <c>MetadataAnalyzer.ValueSpan</c>), then trimmed of
    /// surrounding whitespace.
    ///
    /// <para>Why the trim: <see cref="TryParse"/> trims before parsing, so
    /// <c>BorderBrush="  Red  "</c> is a recognized literal - but the untrimmed span made the
    /// swatch cover the padding too, and a picker commit replaces the whole decorated span, which
    /// silently deleted that padding. Decorating exactly the characters the literal occupies
    /// makes the swatch and the replacement agree with what was parsed. A value that is entirely
    /// whitespace never reaches here (<see cref="TryParse"/> rejects it), so the null case falls
    /// back to the untrimmed span purely for safety.</para>
    /// </summary>
    private static Span ValueSpan(XmlAttributeSyntax attribute, string text)
    {
        var raw = RawValueSpan(attribute);
        return TrimmedSpan(text, raw) ?? raw;
    }

    private static Span RawValueSpan(XmlAttributeSyntax attribute)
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

    // ---- Rule 4: <Setter Property="..." Value="..."/> ----------------------------------------

    private static void CollectSetterValue(XamlDocument doc, IXmlElementSyntax element, List<ColorOccurrence> occurrences)
    {
        if ((element.NameNode?.LocalName ?? string.Empty) != "Setter")
        {
            return;
        }

        XmlAttributeSyntax? propertyAttribute = null;
        XmlAttributeSyntax? valueAttribute = null;

        foreach (var attribute in element.Attributes)
        {
            string prefix = attribute.NameNode?.Prefix ?? string.Empty;
            string localName = attribute.NameNode?.LocalName ?? string.Empty;
            if (prefix.Length > 0)
            {
                continue;
            }

            if (localName == "Property")
            {
                propertyAttribute = attribute;
            }
            else if (localName == "Value")
            {
                valueAttribute = attribute;
            }
        }

        if (propertyAttribute is null || valueAttribute is null)
        {
            return;
        }

        string propertyValue = propertyAttribute.Value ?? string.Empty;
        int dot = propertyValue.LastIndexOf('.');
        string propertyName = dot >= 0 ? propertyValue[(dot + 1)..] : propertyValue;
        if (!MatchesHeuristicSuffix(propertyName))
        {
            return;
        }

        string literal = valueAttribute.Value ?? string.Empty;
        if (literal.Length == 0 || MarkupExtensionParser.IsMarkupExtension(literal))
        {
            return;
        }

        if (TryParse(literal, out var color, out var syntax))
        {
            occurrences.Add(new ColorOccurrence(ValueSpan(valueAttribute, doc.Text), color, syntax));
        }
    }

    // ---- Rule 3: <Color x:Key="...">#FF112233</Color> ------------------------------------------

    private static void CollectColorElementText(XamlDocument doc, IXmlElementSyntax element, List<ColorOccurrence> occurrences)
    {
        if ((element.NameNode?.LocalName ?? string.Empty) != "Color")
        {
            return;
        }

        foreach (var node in element.Content)
        {
            if (node is not XmlTextSyntax textNode)
            {
                continue;
            }

            var trimmed = TrimmedSpan(doc.Text, ToSpan(textNode.Span));
            if (trimmed is null)
            {
                continue;
            }

            string literal = doc.Text.Substring(trimmed.Value.Start, trimmed.Value.Length);
            if (MarkupExtensionParser.IsMarkupExtension(literal))
            {
                continue;
            }

            if (TryParse(literal, out var color, out var syntax))
            {
                occurrences.Add(new ColorOccurrence(trimmed.Value, color, syntax));
            }
        }
    }

    /// <summary>The span of <paramref name="raw"/> with leading/trailing whitespace trimmed off,
    /// or null when <paramref name="raw"/> is entirely whitespace (or empty).</summary>
    private static Span? TrimmedSpan(string text, Span raw)
    {
        int start = raw.Start;
        int end = raw.End;

        while (start < end && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        while (end > start && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        return start >= end ? null : new Span(start, end - start);
    }

    private static Span ToSpan(TextSpan span) => new(span.Start, span.Length);
}
