using Microsoft.Language.Xml;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Completion;

/// <summary>What the caret is sitting on, as far as completion is concerned.</summary>
public enum XamlContextKind
{
    ElementName,
    AttributeName,
    AttributeValue,
    ClosingTagName,
    XmlnsValue,
    Text,
}

/// <summary>
/// The classified caret position plus everything the completion engine needs to answer for it.
/// <see cref="Element"/> is the element being typed (<see cref="XamlContextKind.ElementName"/>),
/// the element being closed (<see cref="XamlContextKind.ClosingTagName"/>), or the element that
/// owns the attribute (the two attribute kinds and <see cref="XamlContextKind.XmlnsValue"/>).
/// Any of the nullable members can be null when the parse tree is too broken mid-keystroke to
/// recover them - consumers must degrade rather than assume.
/// </summary>
public sealed class XamlContext
{
    public required XamlContextKind Kind { get; init; }

    /// <summary>Element being typed / owning the attribute.</summary>
    public IXmlElementSyntax? Element { get; init; }

    public IXmlElementSyntax? Parent { get; init; }

    /// <summary>For <see cref="XamlContextKind.ElementName"/>, the prefix typed so far (the part
    /// before ':' in the partial tag name); for the in-tag kinds, the containing element's own
    /// tag prefix. Null when there is no prefix.</summary>
    public string? ElementPrefix { get; init; }

    /// <summary>Full attribute name including any prefix, e.g. "Grid.Row", "x:Name",
    /// "xmlns:controls". For <see cref="XamlContextKind.AttributeName"/> this is the partial word
    /// typed so far (null when nothing has been typed yet).</summary>
    public string? AttributeName { get; init; }

    public string? ValueTextBeforeCursor { get; init; }

    /// <summary>Innermost markup extension at the caret, when the attribute value is one.</summary>
    public MarkupExtensionNode? MarkupExtension { get; init; }
}

/// <summary>
/// Classifies a caret offset inside a XAML document into a <see cref="XamlContext"/>.
///
/// The classification is driven by a character scanner over the raw text, NOT by the parse tree.
/// That is deliberate: mid-keystroke markup ("&lt;Tex", "&lt;TextBlock ") is exactly the input a
/// tree is least able to describe, and <c>Microsoft.Language.Xml</c>'s recovery puts the caret on
/// trivia *after* the incomplete element's span, so <c>FindElementAt(offset)</c> answers with the
/// enclosing ancestor rather than the element being typed. The tree is still used - but only to
/// look up an element by the exact document offset of its '&lt;', which recovery does get right.
///
/// The scanner runs FORWARD from the start of the document rather than backward from the caret.
/// A backward scan for "the nearest unmatched &lt; or &gt;" cannot know whether the character it
/// found was inside a quoted attribute value: <c>&lt;Page Title="a &gt; b" /&gt;</c> would be
/// misread as "the tag ended at that '&gt;'". Going forward carries the quote state with it, and
/// picks up comments, CDATA and processing instructions for free. It costs one pass over the text
/// before the caret per request, which is nothing next to parsing the document in the first place.
/// </summary>
public static class XamlContextResolver
{
    public static XamlContext Resolve(XamlDocument doc, int offset)
    {
        if (doc is null)
        {
            return new XamlContext { Kind = XamlContextKind.Text };
        }

        string text = doc.Text ?? string.Empty;
        offset = Math.Clamp(offset, 0, text.Length);

        var scan = Scan(text, offset);

        return scan.State switch
        {
            ScanState.Tag => InTag(doc, text, offset, scan.TagStart),
            ScanState.AttributeValue => InAttributeValue(doc, text, offset, scan),
            _ => OutsideAnyTag(doc, offset),
        };
    }

    private static XamlContext OutsideAnyTag(XamlDocument doc, int offset)
    {
        // Element content, a comment, CDATA, a processing instruction, or a DTD declaration.
        // The engine treats all of these the same way (silence), so they share one kind.
        var element = doc.FindElementAt(offset);
        return new XamlContext
        {
            Kind = XamlContextKind.Text,
            Element = element,
            Parent = element?.Parent,
        };
    }

    private static XamlContext InTag(XamlDocument doc, string text, int offset, int tagStart)
    {
        int nameStart = tagStart + 1;
        bool isClosingTag = nameStart < text.Length && text[nameStart] == '/';
        if (isClosingTag)
        {
            nameStart++;
        }

        int nameEnd = nameStart;
        while (nameEnd < text.Length && IsNameChar(text[nameEnd]))
        {
            nameEnd++;
        }

        // The caret is still inside (or immediately at the end of) the tag name.
        if (offset <= nameEnd)
        {
            // Clamped at BOTH ends: with the caret between '<' and '/' of an end tag, nameStart
            // (past the '/') sits after the caret, and an unclamped slice would throw.
            string typedName = text[nameStart..Math.Clamp(offset, nameStart, text.Length)];

            if (isClosingTag)
            {
                // An end tag never starts an element, so there is nothing to look up by tagStart -
                // the element being closed is simply the one enclosing this position.
                var closing = doc.FindElementAt(tagStart);
                return new XamlContext
                {
                    Kind = XamlContextKind.ClosingTagName,
                    Element = closing,
                    Parent = closing?.Parent,
                    ElementPrefix = PrefixOf(typedName),
                };
            }

            var element = FindElementStartingAt(doc, tagStart);
            return new XamlContext
            {
                Kind = XamlContextKind.ElementName,
                Element = element,
                Parent = element is not null ? element.Parent : doc.FindElementAt(tagStart),
                ElementPrefix = PrefixOf(typedName),
            };
        }

        // An END tag has no attributes. Without this, "</Grid |>" fell through to the attribute
        // branch below and was answered with the whole global attached-property + directive list.
        if (isClosingTag)
        {
            var closingTag = doc.FindElementAt(tagStart);
            return new XamlContext
            {
                Kind = XamlContextKind.ClosingTagName,
                Element = closingTag,
                Parent = closingTag?.Parent,
                ElementPrefix = PrefixOf(text[nameStart..nameEnd]),
            };
        }

        // Past the tag name and not inside a quoted value: an attribute name.
        var owner = FindElementStartingAt(doc, tagStart);
        int wordStart = offset;
        while (wordStart > nameEnd && IsNameChar(text[wordStart - 1]))
        {
            wordStart--;
        }

        string typedWord = text[wordStart..offset];

        return new XamlContext
        {
            Kind = XamlContextKind.AttributeName,
            Element = owner,
            Parent = owner is not null ? owner.Parent : doc.FindElementAt(tagStart),
            ElementPrefix = PrefixOf(text[nameStart..nameEnd]),
            AttributeName = typedWord.Length > 0 ? typedWord : null,
        };
    }

    private static XamlContext InAttributeValue(XamlDocument doc, string text, int offset, ScanResult scan)
    {
        int valueStart = scan.QuoteStart + 1;

        // The value ends at its closing quote when one exists. Mid-keystroke it often doesn't, so
        // a newline or a '<' (neither of which can legally appear inside an attribute value)
        // terminates the scan too - otherwise an unterminated quote would swallow the whole rest
        // of the document into the "value" and hand it to the markup-extension parser.
        int valueEnd = offset;
        while (valueEnd < text.Length &&
               text[valueEnd] != scan.QuoteChar &&
               text[valueEnd] != '\n' &&
               text[valueEnd] != '<')
        {
            valueEnd++;
        }

        string attributeName = ReadAttributeNameBefore(text, scan.QuoteStart);
        string valueBeforeCursor = text[valueStart..offset];
        string wholeValue = text[valueStart..Math.Max(valueEnd, valueStart)];

        MarkupExtensionNode? markupExtension = null;
        if (MarkupExtensionParser.IsMarkupExtension(wholeValue))
        {
            markupExtension = MarkupExtensionParser.Parse(wholeValue, valueStart)?.InnermostAt(offset);
        }

        var owner = FindElementStartingAt(doc, scan.TagStart);

        int nameStart = scan.TagStart + 1;
        int nameEnd = nameStart;
        while (nameEnd < text.Length && IsNameChar(text[nameEnd]))
        {
            nameEnd++;
        }

        bool isXmlns = attributeName == "xmlns" ||
                       attributeName.StartsWith("xmlns:", StringComparison.Ordinal);

        return new XamlContext
        {
            Kind = isXmlns ? XamlContextKind.XmlnsValue : XamlContextKind.AttributeValue,
            Element = owner,
            Parent = owner?.Parent,
            ElementPrefix = PrefixOf(text[nameStart..Math.Max(nameEnd, nameStart)]),
            AttributeName = attributeName.Length > 0 ? attributeName : null,
            ValueTextBeforeCursor = valueBeforeCursor,
            MarkupExtension = markupExtension,
        };
    }

    // Walks back from an attribute value's opening quote over "  =  " to the attribute name that
    // owns it. Returns "" when the quote isn't preceded by an '=' (a stray quote inside a tag).
    private static string ReadAttributeNameBefore(string text, int quoteStart)
    {
        int i = quoteStart - 1;
        while (i >= 0 && char.IsWhiteSpace(text[i]))
        {
            i--;
        }

        if (i < 0 || text[i] != '=')
        {
            return string.Empty;
        }

        i--;
        while (i >= 0 && char.IsWhiteSpace(text[i]))
        {
            i--;
        }

        int end = i + 1;
        while (i >= 0 && IsNameChar(text[i]))
        {
            i--;
        }

        int start = i + 1;
        return start < end ? text[start..end] : string.Empty;
    }

    /// <summary>
    /// The element whose opening '&lt;' sits at exactly <paramref name="tagStart"/>. This is the
    /// one tree lookup the resolver relies on, and the one recovery gets right even for an
    /// unterminated tag: <c>&lt;Tex</c> still produces an element node spanning from its '&lt;'.
    /// <c>FindElementAt(offset)</c> cannot be used instead, because for an unterminated tag the
    /// caret sits on the trivia just past the element's span and therefore resolves to the
    /// enclosing ancestor.
    /// </summary>
    private static IXmlElementSyntax? FindElementStartingAt(XamlDocument doc, int tagStart)
    {
        if (tagStart < 0)
        {
            return null;
        }

        foreach (var element in doc.Descendants())
        {
            if (element.AsNode is { } node && node.Span.Start == tagStart)
            {
                return element;
            }
        }

        return null;
    }

    private static string? PrefixOf(string name)
    {
        int colon = name.IndexOf(':');
        return colon > 0 ? name[..colon] : null;
    }

    // XML name characters, plus ':' (prefix separator) and '.' (property/attached-property
    // separator) - the two punctuation marks XAML puts inside an element or attribute name.
    private static bool IsNameChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == ':';

    private enum ScanState
    {
        Content,
        Tag,
        AttributeValue,
        Comment,
        CData,
        ProcessingInstruction,
        Declaration,
    }

    private readonly record struct ScanResult(ScanState State, int TagStart, int QuoteStart, char QuoteChar);

    private static ScanResult Scan(string text, int offset)
    {
        var state = ScanState.Content;
        int tagStart = -1;
        int quoteStart = -1;
        char quoteChar = '\0';
        int i = 0;

        while (i < offset)
        {
            switch (state)
            {
                case ScanState.Content:
                    if (text[i] != '<')
                    {
                        i++;
                    }
                    else if (Matches(text, i, "<!--"))
                    {
                        state = ScanState.Comment;
                        i += 4;
                    }
                    else if (Matches(text, i, "<![CDATA["))
                    {
                        state = ScanState.CData;
                        i += 9;
                    }
                    else if (Matches(text, i, "<?"))
                    {
                        state = ScanState.ProcessingInstruction;
                        i += 2;
                    }
                    else if (Matches(text, i, "<!"))
                    {
                        state = ScanState.Declaration;
                        i += 2;
                    }
                    else
                    {
                        tagStart = i;
                        state = ScanState.Tag;
                        i++;
                    }

                    break;

                case ScanState.Tag:
                    if (text[i] == '>')
                    {
                        state = ScanState.Content;
                        tagStart = -1;
                        i++;
                    }
                    else if (text[i] == '"' || text[i] == '\'')
                    {
                        quoteChar = text[i];
                        quoteStart = i;
                        state = ScanState.AttributeValue;
                        i++;
                    }
                    else
                    {
                        i++;
                    }

                    break;

                case ScanState.AttributeValue:
                    // The closing quote is the normal exit. The other two are recovery: mid-typing,
                    // an opening quote often has no partner yet, and waiting for one desynchronizes
                    // the scanner for the WHOLE rest of the document - every later element's caret
                    // then reports the unterminated element's tag. Neither '<' nor a newline can
                    // legally appear inside an attribute value, so both are far better evidence that
                    // the value ended than that it continues. This mirrors the identical heuristic
                    // InAttributeValue uses to find the value's end. Cost: a genuinely multi-line
                    // attribute value (legal, but vanishingly rare in XAML) classifies as Text past
                    // its first newline - a missing completion, never a wrong one.
                    if (text[i] == quoteChar)
                    {
                        state = ScanState.Tag;
                        i++;
                    }
                    else if (text[i] == '<')
                    {
                        // Deliberately not consumed: let the Content case re-read it, so "<!--",
                        // "<![CDATA[" and "<?" are still recognized here.
                        state = ScanState.Content;
                    }
                    else if (text[i] == '\n')
                    {
                        state = ScanState.Content;
                        i++;
                    }
                    else
                    {
                        i++;
                    }

                    break;

                case ScanState.Comment:
                    if (Matches(text, i, "-->"))
                    {
                        state = ScanState.Content;
                        i += 3;
                    }
                    else
                    {
                        i++;
                    }

                    break;

                case ScanState.CData:
                    if (Matches(text, i, "]]>"))
                    {
                        state = ScanState.Content;
                        i += 3;
                    }
                    else
                    {
                        i++;
                    }

                    break;

                case ScanState.ProcessingInstruction:
                    if (Matches(text, i, "?>"))
                    {
                        state = ScanState.Content;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }

                    break;

                default: // ScanState.Declaration - <!DOCTYPE ...>
                    if (text[i] == '>')
                    {
                        state = ScanState.Content;
                    }

                    i++;
                    break;
            }
        }

        return new ScanResult(state, tagStart, quoteStart, quoteChar);
    }

    private static bool Matches(string text, int index, string token) =>
        index + token.Length <= text.Length &&
        string.CompareOrdinal(text, index, token, 0, token.Length) == 0;
}
