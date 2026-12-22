using System.Text;
using Microsoft.Language.Xml;
using UnoLsp.Features.Diagnostics;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Formatting;

/// <summary>
/// Reprints a XAML document from its parsed syntax tree rather than patching the original text:
/// element/attribute structure, ordering and layout are fully recomputed from
/// <see cref="XamlDocument"/>'s tree, while attribute values, comments, CDATA and text content
/// are copied out of the original source byte-for-byte (via each node's <c>Span</c>) so their
/// content is never altered, only repositioned.
///
/// <see cref="FormatRange"/> reuses the same printer at element granularity: it reprints only
/// the outermost elements a selection contains ENTIRELY, in place and at the column they already
/// occupy, and leaves every other byte of the document alone.
///
/// Pure and static, and never throws: any unanticipated tree shape falls back to returning the
/// input unchanged, matching the tolerant style of the rest of UnoLsp.Parsing/Features.
/// </summary>
public static class XamlFormatter
{
    // x:Class leads group 1. It is the root element's identity - the one
    // attribute a reader looks for first - and the README, the scaffolding templates and every
    // hand-written Uno page already put it there. Leaving it out dropped it into group 4 with the
    // ordinary attributes, so formatting a scaffolded page moved x:Class BELOW x:Name.
    private static readonly string[] Group1 = { "x:Class", "x:Key", "x:Uid", "x:Name", "Name" };

    private static readonly string[] Group2 =
    {
        "Grid.Row", "Grid.RowSpan", "Grid.Column", "Grid.ColumnSpan",
        "Canvas.Left", "Canvas.Top", "Canvas.ZIndex",
    };

    private static readonly string[] Group3 =
    {
        "Width", "Height", "MinWidth", "MinHeight", "MaxWidth", "MaxHeight",
        "Margin", "Padding", "HorizontalAlignment", "VerticalAlignment",
    };

    // Elements whose CONTENT is a WhitespaceSignificantCollection at runtime (the
    // Inlines collection: TextBlock.Inlines, Span.Inlines, Paragraph.Inlines, and the Run-family
    // inline elements that can themselves nest further inlines) - literal whitespace between
    // their direct children is part of the rendered text, not formatting, even when every child
    // happens to be an element (e.g. <TextBlock><Run>a</Run> <Run>b</Run></TextBlock>, where the
    // single space between the two Runs must survive). RichTextBlock is deliberately excluded:
    // its direct children are block elements (Paragraph, ...), not inlines - keeping this list to
    // exactly the inline/text family avoids forcing unrelated block containers onto one line.
    private static readonly HashSet<string> WhitespaceSignificantContainers = new(StringComparer.Ordinal)
    {
        "TextBlock", "Span", "Bold", "Italic", "Underline", "Hyperlink", "Paragraph",
    };

    /// <summary>Reformats the whole document. See the type doc comment for the overall strategy.</summary>
    public static string Format(string text, FormatOptions options)
    {
        text ??= string.Empty;
        options ??= new FormatOptions();

        try
        {
            var doc = XamlDocument.Parse(text);

            // Rule 7: a document with UNO0001 well-formedness errors (mismatched/missing end
            // tags) is a no-op. Rebuilding a tree the parser itself couldn't recover cleanly
            // would silently rewrite the author's intent instead of just reindenting it.
            if (WellFormednessAnalyzer.Analyze(doc).Any(d => d.Code == "UNO0001"))
            {
                return text;
            }

            var rootElement = doc.RootElement;
            if (rootElement is null)
            {
                // Nothing recoverable to print (empty input, or text with no recognizable
                // element at all) - leave it exactly as-is.
                return text;
            }

            string newLine = DetectNewLine(text);
            string indentUnit = options.UseSpaces ? new string(' ', Math.Max(options.IndentSize, 0)) : "\t";
            var ctx = new Ctx(text, new StringBuilder(text.Length), newLine, indentUnit, options);

            PrintProlog(ctx, doc.Root);
            PrintElement(ctx, rootElement, depth: 0, isRoot: true);
            PrintTrailingMisc(ctx, doc.Root);
            ctx.Output.Append(newLine); // Every formatted document ends with exactly one trailing newline.

            return ctx.Output.ToString();
        }
        catch
        {
            // Formatting must never throw - fall back to the original text for any shape this
            // printer didn't anticipate.
            return text;
        }
    }

    /// <summary>
    /// Element-granularity range formatting: reprints the OUTERMOST elements that
    /// <c>[start, end)</c> (expanded to whole lines) contains ENTIRELY, and leaves every other
    /// byte of the document exactly as it was.
    ///
    /// The replacement for one element is <see cref="ComputeRangeEdits"/>'s job; this just
    /// applies them, back to front so earlier offsets stay valid. A range that contains no
    /// complete element - only attributes, only an element's first line, only text - changes
    /// nothing at all, and neither does a malformed (UNO0001) document. Never throws.
    ///
    /// TRAILING-NEWLINE RULE: a replacement is the element's subtree text alone, with no
    /// trailing newline and no leading indent of its own, so range formatting never adds or
    /// removes a line anywhere in the document. <see cref="Format"/>, by contrast, always ends
    /// its output with exactly one newline - so over a root element starting at offset 0,
    /// <c>Format(text)</c> equals <c>FormatRange(text, rootSpan)</c> when the input already
    /// ended in a newline, and equals it plus one newline when the input ended without one.
    /// </summary>
    public static string FormatRange(string text, int start, int end, FormatOptions options)
    {
        text ??= string.Empty;

        try
        {
            var edits = ComputeRangeEdits(text, start, end, options);
            if (edits.Count == 0)
            {
                return text;
            }

            var sb = new StringBuilder(text);
            for (int i = edits.Count - 1; i >= 0; i--)
            {
                var edit = edits[i];
                sb.Remove(edit.Span.Start, edit.Span.Length).Insert(edit.Span.Start, edit.NewText);
            }

            return sb.ToString();
        }
        catch
        {
            return text;
        }
    }

    /// <summary>
    /// The individual element replacements <see cref="FormatRange"/> would apply, in document
    /// order and guaranteed disjoint - one per selected element, so the LSP range-formatting
    /// handler can emit one <c>TextEdit</c> per element instead of rewriting the whole file.
    ///
    /// Selection, in order:
    /// <list type="number">
    /// <item>expand <c>[start, end)</c> to whole lines (an end already sitting at column 0 is
    /// left alone - that is how an editor spells "up to but not including this line");</item>
    /// <item>keep every element whose ENTIRE span - the '&lt;' of its start tag through the
    /// '&gt;' of its end tag or self-closing tag, leading whitespace excluded - lies inside
    /// that expanded range;</item>
    /// <item>drop any of those that sits inside another one, so only the outermost survive.</item>
    /// </list>
    ///
    /// Each survivor is reprinted by the same printer <see cref="Format"/> uses, at the column
    /// its start tag already occupies (<see cref="BaseIndentOf"/>) - its own leading whitespace
    /// is outside the replaced span and never moves, so the subtree stays put and only its
    /// interior is normalized. The document root is printed as the root (rule 3's xmlns block
    /// applies); every other element is printed as a non-root even when it carries xmlns
    /// declarations of its own (rule 4).
    ///
    /// Returns an empty list - never null, never throws - for a malformed (UNO0001) document,
    /// an unparseable one, a range containing no complete element, or any unanticipated failure.
    /// </summary>
    public static IReadOnlyList<RangeEdit> ComputeRangeEdits(string text, int start, int end, FormatOptions options)
    {
        text ??= string.Empty;
        options ??= new FormatOptions();

        try
        {
            var doc = XamlDocument.Parse(text);

            // Rule 7, exactly as in Format: a document the parser could not recover cleanly is
            // never rewritten, whether the caller asked for all of it or a corner of it.
            if (WellFormednessAnalyzer.Analyze(doc).Any(d => d.Code == "UNO0001"))
            {
                return Array.Empty<RangeEdit>();
            }

            var rootElement = doc.RootElement;
            if (rootElement is null || !TryElementSpan(rootElement, out var rootSpan))
            {
                return Array.Empty<RangeEdit>();
            }

            var (lo, hi) = ExpandToWholeLines(text, start, end);
            if (hi <= lo)
            {
                return Array.Empty<RangeEdit>();
            }

            string newLine = DetectNewLine(text);
            string indentUnit = options.UseSpaces ? new string(' ', Math.Max(options.IndentSize, 0)) : "\t";

            var edits = new List<RangeEdit>();

            // doc.Descendants() is a pre-order walk, so an element always precedes its own
            // descendants: once one is selected, everything starting before its end is inside it
            // and everything starting at or after its end cannot contain it. Tracking a single
            // "covered up to" offset is therefore enough to keep only the outermost, without
            // relying on node identity holding across Parent lookups.
            int coveredEnd = -1;
            foreach (var element in doc.Descendants())
            {
                if (!TryElementSpan(element, out var span) || span.Start < coveredEnd)
                {
                    continue;
                }

                if (span.Start < lo || span.End > hi)
                {
                    continue;
                }

                coveredEnd = span.End;

                bool isRoot = span.Start == rootSpan.Start && span.Length == rootSpan.Length;
                var ctx = new Ctx(
                    text, new StringBuilder(), newLine, indentUnit, options, BaseIndentOf(text, span.Start));
                PrintElement(ctx, element, depth: 0, isRoot: isRoot, suppressLeadingIndent: true);

                edits.Add(new RangeEdit(span, ctx.Output.ToString()));
            }

            return edits;
        }
        catch
        {
            // Same contract as Format: range formatting must never throw. "No edits" is always a
            // safe answer - the caller leaves the document alone.
            return Array.Empty<RangeEdit>();
        }
    }

    /// <summary>
    /// One element-scoped replacement: <see cref="Span"/> is the element's ORIGINAL span in the
    /// document being formatted (start tag through end tag, leading whitespace excluded) and
    /// <see cref="NewText"/> is its reprinted subtree, with no trailing newline and no leading
    /// indent of its own.
    /// </summary>
    public readonly record struct RangeEdit(Span Span, string NewText);

    // The element's span as the printer needs it: from the '<' of the start tag through the '>'
    // that closes it. Microsoft.Language.Xml's Span already excludes leading trivia (FullSpan is
    // the one that includes it), which is exactly the boundary we want - the whitespace in front
    // of an element belongs to the document around it, not to the element, so replacing this
    // span can never disturb the indentation of the line the element sits on.
    private static bool TryElementSpan(IXmlElementSyntax element, out Span span)
    {
        if (element is SyntaxNode node && node.Span.Length > 0)
        {
            span = new Span(node.Span.Start, node.Span.Length);
            return true;
        }

        span = default;
        return false;
    }

    // Expands a caller's [start, end) to whole lines. The start always moves back to its line's
    // first character. The end moves forward to the end of its line EXCEPT when it already sits
    // at the start of a line (and the range is non-empty): "line 3 column 0" is how an editor
    // spells "everything up to but not including line 3", and swallowing that line would format
    // an element the user never selected.
    private static (int Lo, int Hi) ExpandToWholeLines(string text, int start, int end)
    {
        int lo = Math.Clamp(start, 0, text.Length);
        int hi = Math.Clamp(end, 0, text.Length);
        if (hi < lo)
        {
            (lo, hi) = (hi, lo);
        }

        lo = LineStartAt(text, lo);

        if (hi > lo && text[hi - 1] == '\n')
        {
            return (lo, hi);
        }

        int newline = text.IndexOf('\n', hi);
        return (lo, newline < 0 ? text.Length : newline);
    }

    private static int LineStartAt(string text, int offset)
    {
        int i = Math.Clamp(offset, 0, text.Length);
        while (i > 0 && text[i - 1] != '\n')
        {
            i--;
        }

        return i;
    }

    // The indentation a range-formatted subtree is printed relative to: the text between the
    // start of the element's line and its '<'. Normally that is the element's own indentation,
    // copied verbatim so tabs stay tabs and an odd column stays put; when the start tag is NOT
    // first on its line (say a child glued after its parent's start tag), the same column is
    // reproduced with spaces so the subtree still lines up under where the tag actually is.
    private static string BaseIndentOf(string text, int spanStart)
    {
        int lineStart = LineStartAt(text, spanStart);
        string prefix = text[lineStart..spanStart];

        foreach (char c in prefix)
        {
            if (!char.IsWhiteSpace(c))
            {
                return new string(' ', prefix.Length);
            }
        }

        return prefix;
    }

    // Counts "\r\n" pairs against lone "\n"s and keeps whichever is more common. A tie prefers
    // CRLF (as long as at least one CRLF is present) - "no clear majority either way" should
    // favor the more information-preserving choice (a lone "\n" is indistinguishable from "no
    // opinion", whereas an actual "\r\n" pair is explicit evidence the author uses CRLF
    // somewhere). The true no-newlines-at-all case (both zero) still defaults to "\n".
    private static string DetectNewLine(string text)
    {
        int crlf = 0;
        int lfOnly = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n')
            {
                continue;
            }

            if (i > 0 && text[i - 1] == '\r')
            {
                crlf++;
            }
            else
            {
                lfOnly++;
            }
        }

        return crlf > 0 && crlf >= lfOnly ? "\r\n" : "\n";
    }

    private static void PrintProlog(Ctx ctx, XmlDocumentSyntax root)
    {
        var prologue = root.Prologue;
        if (prologue is not null && prologue.Width > 0)
        {
            ctx.Output.Append(ctx.Slice(prologue.Span)).Append(ctx.NewLine);
        }

        foreach (var misc in root.PrecedingMisc)
        {
            if (misc is XmlCommentSyntax or XmlProcessingInstructionSyntax)
            {
                ctx.Output.Append(ctx.Slice(misc.Span)).Append(ctx.NewLine);
            }
        }
    }

    private static void PrintTrailingMisc(Ctx ctx, XmlDocumentSyntax root)
    {
        foreach (var misc in root.FollowingMisc)
        {
            if (misc is XmlCommentSyntax or XmlProcessingInstructionSyntax)
            {
                ctx.Output.Append(ctx.NewLine).Append(ctx.Slice(misc.Span));
            }
        }
    }

    private static void PrintElement(
        Ctx ctx,
        IXmlElementSyntax element,
        int depth,
        bool isRoot,
        bool inline = false,
        bool suppressLeadingIndent = false)
    {
        // "inline" is set only when this element is one item inside a mixed-content run (see
        // PrintMixedInlineContent) - it's continuing an existing line, not starting a fresh one,
        // so it gets no leading indent of its own.
        //
        // "suppressLeadingIndent" is the range-formatting entry point (ComputeRangeEdits): the
        // element's own indentation already sits in the document, OUTSIDE the span being
        // replaced, so it must not be printed again - but it still counts for everything
        // measured from it, i.e. attribute alignment and where the end tag lands. That is what
        // separates it from "inline", which has no indentation at all.
        string indent = inline ? string.Empty : Indent(ctx, depth);
        string name = element.Name ?? string.Empty;
        var attrs = OrderAttributesForElement(ctx, element.Attributes, isRoot);
        bool selfClosing = element is XmlEmptyElementSyntax;

        WriteOpeningTag(ctx, indent, !suppressLeadingIndent, name, attrs, isRoot, selfClosing);

        if (selfClosing)
        {
            // Rule 8: self-closing elements are never expanded into a start/end pair - the
            // opening tag above already wrote the trailing " />".
            return;
        }

        PrintPairedContent(ctx, element.Content, depth, name, indent);
    }

    private static void WriteOpeningTag(
        Ctx ctx,
        string indent,
        bool emitIndent,
        string name,
        IReadOnlyList<XmlAttributeSyntax> attrs,
        bool isRoot,
        bool selfClosing)
    {
        var sb = ctx.Output;

        // "head" is the tag's full width from the start of its line - what continuation lines
        // align under - even when the indent itself is already in the document and so is not
        // emitted again (see PrintElement's suppressLeadingIndent).
        string head = indent + "<" + name;
        if (emitIndent)
        {
            sb.Append(indent);
        }

        sb.Append('<').Append(name);

        if (attrs.Count == 0)
        {
            sb.Append(selfClosing ? " />" : ">");
            return;
        }

        // Rule 3: on the root, xmlns declarations are ALWAYS one-per-line, regardless of the
        // threshold - so as soon as the root carries any xmlns attribute alongside anything
        // else, the whole tag is already committed to multi-line layout. Rule 2 then governs
        // every other case (root or not) purely by attribute count vs. the threshold.
        int xmlnsCount = attrs.Count(IsXmlnsAttribute);
        bool forceMultilineForRootXmlns = isRoot && xmlnsCount >= 1 && attrs.Count > 1;
        bool multiline = forceMultilineForRootXmlns || attrs.Count > ctx.Options.AttributesPerLineThreshold;

        if (!multiline)
        {
            foreach (var attribute in attrs)
            {
                sb.Append(' ').Append(FormatAttribute(ctx, attribute));
            }

            sb.Append(selfClosing ? " />" : ">");
            return;
        }

        // Classic XAML style: the first attribute stays on the element's own line; every
        // attribute after it gets its own line, aligned under the first attribute's column.
        // Alignment padding is always spaces (not IndentUnit) - it exists to make columns line
        // up visually regardless of whether the surrounding indentation uses spaces or tabs.
        string pad = new string(' ', head.Length + 1);
        sb.Append(' ').Append(FormatAttribute(ctx, attrs[0]));
        for (int i = 1; i < attrs.Count; i++)
        {
            sb.Append(ctx.NewLine).Append(pad).Append(FormatAttribute(ctx, attrs[i]));
        }

        sb.Append(selfClosing ? " />" : ">");
    }

    private static string FormatAttribute(Ctx ctx, XmlAttributeSyntax attribute)
    {
        string name = attribute.Name ?? string.Empty;
        var valueNode = attribute.ValueNode;

        // Rule 5: attribute values are byte-identical to the input, quotes included - slicing
        // the value node's own span (rather than using its decoded .Value) is what guarantees
        // that, since it never runs the parser's entity/quote normalization.
        return valueNode is null ? name : name + "=" + ctx.Slice(valueNode.Span);
    }

    private static void PrintPairedContent(Ctx ctx, SyntaxList<XmlNodeSyntax> content, int depth, string name, string indent)
    {
        var items = ClassifyContent(ctx, content);

        if (items.Count == 0)
        {
            // An open/close pair with empty content stays a pair (never collapses to
            // self-closing - rule 8), but with nothing between the tags there is no reason to
            // spend an extra line on it either.
            ctx.Output.Append("</").Append(name).Append('>');
            return;
        }

        // Inside a whitespace-significant inline container (TextBlock.Inlines and
        // friends - see WhitespaceSignificantContainers), literal whitespace between DIRECT
        // children is part of the rendered text even when every child happens to be an element
        // (e.g. <TextBlock><Run>a</Run> <Run>b</Run></TextBlock>) - ClassifyContent already
        // tracks whether any such gap existed via GapBefore (from that node's own leading
        // trivia, confirmed by inspection to be where the parser puts it for an all-element
        // content list), it's just never been *used* outside the "has real text" case below.
        // Forcing the inline path here is what makes that gap survive instead of being silently
        // discarded and replaced with block indentation.
        if (items.Any(i => i.Kind == ContentKind.Text) || IsWhitespaceSignificantContainer(name))
        {
            // Mixed content (text interleaved with elements/comments/etc.), a lone text run, or
            // (per the above) any content of a whitespace-significant container - all render
            // inline; see PrintMixedInlineContent's own doc comment for why block
            // (one-item-per-line) layout is wrong for anything where whitespace is meaningful.
            PrintMixedInlineContent(ctx, items, depth, name);
            return;
        }

        // Pure block content from here down: every item is an element/comment/CDATA/PI, no real
        // text anywhere in this container - one item per line, blank lines collapsed to at most
        // one (rule 6).
        string childIndent = Indent(ctx, depth + 1);
        ctx.Output.Append(ctx.NewLine);
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                ctx.Output.Append(ctx.NewLine);
                if (items[i].BlankBefore)
                {
                    // Rule 6: at most one blank line between siblings, however many the author
                    // originally left.
                    ctx.Output.Append(ctx.NewLine);
                }
            }

            AppendBlockContentItem(ctx, items[i], depth + 1, childIndent);
        }

        ctx.Output.Append(ctx.NewLine).Append(indent).Append("</").Append(name).Append('>');
    }

    // Only ever called with elements/comments/CDATA/PI items - PrintPairedContent routes
    // anything containing a Text item through PrintMixedInlineContent instead, so ContentKind.Text
    // can never reach here.
    private static void AppendBlockContentItem(Ctx ctx, ContentItem item, int depth, string childIndent)
    {
        switch (item.Kind)
        {
            case ContentKind.Element:
                // PrintElement writes its own indent - it starts a fresh line here (blank-line
                // handling and the newline before it already happened in PrintPairedContent).
                PrintElement(ctx, (IXmlElementSyntax)item.Node, depth, isRoot: false);
                break;

            case ContentKind.Comment:
            case ContentKind.CData:
            case ContentKind.ProcessingInstruction:
                // Rule 5: comments and CDATA are emitted verbatim in place - item.Raw is the
                // exact original source slice, delimiters included.
                ctx.Output.Append(childIndent).Append(item.Raw);
                break;

            case ContentKind.Text:
                break; // unreachable - see method doc comment.
        }
    }

    /// <summary>
    /// Renders a content list that contains real text - either a lone text run (e.g.
    /// <c>&lt;x:Double x:Key="K"&gt;24&lt;/x:Double&gt;</c>) or genuine mixed content (text
    /// interleaved with inline elements, e.g. <c>Hello &lt;Bold&gt;hi&lt;/Bold&gt; world</c>) -
    /// entirely inline, on one line.
    ///
    /// Block (one-item-per-line) layout is wrong here: reflowing text onto its own indented line
    /// changes what a XAML consumer actually renders, because the whitespace between two content
    /// items is part of the rendered text, not just formatting. So instead of re-deriving a
    /// "reasonable" line-wrap heuristic, every gap between adjacent items collapses to at most a
    /// single semantic space: <see cref="ContentItem.GapBefore"/> (computed once, in
    /// <see cref="ClassifyContent"/>) is true when the ORIGINAL source had ANY whitespace between
    /// this item and the previous one (of any width, any number of newlines) and false when the
    /// two were glued together with none - collapsing preserves the join without ever deleting it
    /// (the bug this replaces: trimming a newline-containing gap down to nothing). The two OUTER
    /// edges (before the first item, after the last) are always fully trimmed - there is never a
    /// space right after the opening tag or right before the closing one.
    /// </summary>
    private static void PrintMixedInlineContent(Ctx ctx, List<ContentItem> items, int depth, string name)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0 && items[i].GapBefore)
            {
                ctx.Output.Append(' ');
            }

            AppendInlineContentItem(ctx, items[i], depth);
        }

        ctx.Output.Append("</").Append(name).Append('>');
    }

    private static void AppendInlineContentItem(Ctx ctx, ContentItem item, int depth)
    {
        switch (item.Kind)
        {
            case ContentKind.Element:
                PrintElement(ctx, (IXmlElementSyntax)item.Node, depth, isRoot: false, inline: true);
                break;

            case ContentKind.Comment:
            case ContentKind.CData:
            case ContentKind.ProcessingInstruction:
                ctx.Output.Append(item.Raw);
                break;

            case ContentKind.Text:
                // Only the item's own INTERIOR survives verbatim (rule 5) - its own
                // leading/trailing whitespace is represented by this item's GapBefore and the
                // next item's GapBefore instead, never emitted directly, so it can never be
                // double-counted or silently dropped.
                ctx.Output.Append(item.Raw.Trim());
                break;
        }
    }

    // Splits an element's Content list into the structural children that matter for layout
    // (child elements, comments, CDATA, processing instructions, and any non-whitespace text)
    // while tracking, for each item: how many blank source lines separated it from the previous
    // one (BlankBefore, used by rule 6's block layout) and whether ANY whitespace at all
    // separated it from the previous one (GapBefore, used by PrintMixedInlineContent's join
    // collapsing). Both are derived once here rather than re-scanned per item.
    //
    // Two different sources feed both signals, depending on shape (confirmed by inspecting real
    // parse trees): in a "pure element" container (no actual text content, e.g. a Grid whose
    // only children are other elements/comments), the parser does NOT represent inter-sibling
    // whitespace as separate XmlText nodes at all - it attaches the whole gap as LEADING TRIVIA
    // on the following node instead (GetTrailingTrivia() on the preceding node is always empty).
    // Once a container has genuine text content, though, the surrounding whitespace is part of
    // an XmlText node's own Span instead - and since GetLeadingTrivia()/GetTrailingTrivia() are
    // then both empty on that text node, a gap AFTER a text item has to be captured from that
    // node's own TRAILING whitespace run before it's handed to the next Add() call (see
    // trailingGapLength below).
    private static List<ContentItem> ClassifyContent(Ctx ctx, SyntaxList<XmlNodeSyntax> content)
    {
        var items = new List<ContentItem>();
        int pendingNewlines = 0;
        int pendingGapLength = 0;
        bool sawFirst = false;

        void Add(ContentKind kind, SyntaxNode node, string raw, int trailingGapLength)
        {
            items.Add(new ContentItem(
                kind, node, raw,
                BlankBefore: sawFirst && pendingNewlines >= 2,
                GapBefore: sawFirst && pendingGapLength > 0));
            pendingNewlines = 0;
            pendingGapLength = trailingGapLength;
            sawFirst = true;
        }

        foreach (var node in content)
        {
            string leadingTrivia = node.GetLeadingTrivia().ToFullString();
            pendingNewlines += CountNewlines(leadingTrivia);
            pendingGapLength += leadingTrivia.Length;

            if (node is XmlTextSyntax textNode)
            {
                string raw = ctx.Slice(textNode.Span);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    // Purely structural whitespace between siblings (indentation/line breaks) -
                    // not a content item itself, but it still feeds both gap signals.
                    pendingNewlines += CountNewlines(raw);
                    pendingGapLength += raw.Length;
                    continue;
                }

                // Meaningful text: any gap/blank-lines between the previous item and this text
                // live inside the text node's OWN leading whitespace run (never in trivia, per
                // the method doc comment) - count it before that run is discarded below. The
                // node's own TRAILING run similarly holds the gap to whatever comes NEXT, so it
                // seeds pendingGapLength for the following Add() call instead of being counted
                // here.
                string leadingRun = LeadingWhitespaceRun(raw);
                string trailingRun = TrailingWhitespaceRun(raw);
                pendingNewlines += CountNewlines(leadingRun);
                pendingGapLength += leadingRun.Length;
                Add(ContentKind.Text, textNode, raw, trailingRun.Length);
                continue;
            }

            switch (node)
            {
                case XmlElementSyntax or XmlEmptyElementSyntax:
                    Add(ContentKind.Element, node, string.Empty, 0);
                    break;
                case XmlCommentSyntax comment:
                    Add(ContentKind.Comment, comment, ctx.Slice(comment.Span), 0);
                    break;
                case XmlCDataSectionSyntax cdata:
                    Add(ContentKind.CData, cdata, ctx.Slice(cdata.Span), 0);
                    break;
                case XmlProcessingInstructionSyntax pi:
                    Add(ContentKind.ProcessingInstruction, pi, ctx.Slice(pi.Span), 0);
                    break;
                default:
                    // Unrecognized node kind: never observed for real XAML, but the never-
                    // throws contract means "skip it" rather than risking a bad cast.
                    break;
            }
        }

        return items;
    }

    private static string LeadingWhitespaceRun(string s)
    {
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }

        return s[..i];
    }

    private static string TrailingWhitespaceRun(string s)
    {
        int i = s.Length;
        while (i > 0 && char.IsWhiteSpace(s[i - 1]))
        {
            i--;
        }

        return s[i..];
    }

    private static int CountNewlines(string s)
    {
        int n = 0;
        foreach (char c in s)
        {
            if (c == '\n')
            {
                n++;
            }
        }

        return n;
    }

    // Depth is always relative to ctx.BaseIndent, which is empty for whole-document formatting
    // and the selected element's own column for range formatting - so one printer serves both:
    // "depth 0" means "the level this subtree starts at", wherever that is.
    private static string Indent(Ctx ctx, int depth)
    {
        if (depth <= 0)
        {
            return ctx.BaseIndent;
        }

        var sb = new StringBuilder(ctx.BaseIndent.Length + (ctx.IndentUnit.Length * depth));
        sb.Append(ctx.BaseIndent);
        for (int i = 0; i < depth; i++)
        {
            sb.Append(ctx.IndentUnit);
        }

        return sb.ToString();
    }

    // Matches on the element's LOCAL name only (a prefixed "controls:TextBlock" custom control
    // still counts), and requires an EXACT match - a property element like "TextBlock.Resources"
    // is a different local name entirely and correctly falls through to block layout.
    private static bool IsWhitespaceSignificantContainer(string name)
    {
        int colon = name.IndexOf(':');
        string localName = colon >= 0 ? name[(colon + 1)..] : name;
        return WhitespaceSignificantContainers.Contains(localName);
    }

    // xmlns detection can't rely on XmlAttributeSyntax.IsNamespaceDeclaration: that property is
    // only true for the prefixed "xmlns:p" form, not the default "xmlns=" declaration (see
    // XamlDocument.GetNamespaces' own doc comment for the same finding) - so this checks
    // prefix/local-name directly instead, exactly as that method does.
    private static bool IsXmlnsAttribute(XmlAttributeSyntax attribute)
    {
        string prefix = attribute.NameNode?.Prefix ?? string.Empty;
        string local = attribute.NameNode?.LocalName ?? string.Empty;
        return (prefix.Length == 0 && local == "xmlns") || prefix == "xmlns";
    }

    // Rule 3's ordering within the xmlns block: default xmlns first, then xmlns:x, then every
    // other xmlns:* alphabetically by prefix.
    private static int XmlnsGroup(XmlAttributeSyntax attribute)
    {
        string prefix = attribute.NameNode?.Prefix ?? string.Empty;
        string local = attribute.NameNode?.LocalName ?? string.Empty;
        if (prefix.Length == 0 && local == "xmlns")
        {
            return 0;
        }

        return local == "x" ? 1 : 2;
    }

    private static List<XmlAttributeSyntax> OrderAttributesForElement(
        Ctx ctx, IEnumerable<XmlAttributeSyntax> attributes, bool isRoot)
    {
        var all = attributes.ToList();

        if (!isRoot)
        {
            // Rule 4: xmlns attributes on a non-root element are ordinary attributes and sort
            // into group 4 with everything else alphabetical.
            return ctx.Options.OrderAttributes ? OrderByRule4(all) : all;
        }

        // Rule 3 always applies on the root, independent of OrderAttributes: xmlns
        // declarations are pulled to the front and ordered xmlns / xmlns:x / alphabetical.
        // OrderAttributes only decides whether the REMAINING (non-xmlns) attributes get
        // reordered by rule 4's groups, or stay in their original relative order.
        var xmlnsAttrs = all.Where(IsXmlnsAttribute)
            .OrderBy(XmlnsGroup)
            .ThenBy(a => a.NameNode?.LocalName ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        var nonXmlns = all.Where(a => !IsXmlnsAttribute(a)).ToList();
        var orderedNonXmlns = ctx.Options.OrderAttributes ? OrderByRule4(nonXmlns) : nonXmlns;

        xmlnsAttrs.AddRange(orderedNonXmlns);
        return xmlnsAttrs;
    }

    private static List<XmlAttributeSyntax> OrderByRule4(IEnumerable<XmlAttributeSyntax> attrs) =>
        attrs
            .OrderBy(a => Rule4Key(a.Name ?? string.Empty).Group)
            .ThenBy(a => Rule4Key(a.Name ?? string.Empty).Index)
            .ThenBy(
                a => Rule4Key(a.Name ?? string.Empty).Group == 4 ? a.Name ?? string.Empty : string.Empty,
                StringComparer.Ordinal)
            .ToList();

    private static (int Group, int Index) Rule4Key(string name)
    {
        int i = Array.IndexOf(Group1, name);
        if (i >= 0)
        {
            return (1, i);
        }

        i = Array.IndexOf(Group2, name);
        if (i >= 0)
        {
            return (2, i);
        }

        i = Array.IndexOf(Group3, name);
        if (i >= 0)
        {
            return (3, i);
        }

        return (4, 0);
    }

    private enum ContentKind
    {
        Element,
        Comment,
        CData,
        ProcessingInstruction,
        Text,
    }

    private sealed record ContentItem(ContentKind Kind, SyntaxNode Node, string Raw, bool BlankBefore, bool GapBefore);

    // Threaded through every printing method instead of a long parameter list: the immutable
    // inputs (original text, chosen newline/indent strings, options) plus the single mutable
    // output buffer every method appends to.
    private sealed class Ctx
    {
        public Ctx(
            string text,
            StringBuilder output,
            string newLine,
            string indentUnit,
            FormatOptions options,
            string baseIndent = "")
        {
            Text = text;
            Output = output;
            NewLine = newLine;
            IndentUnit = indentUnit;
            Options = options;
            BaseIndent = baseIndent;
        }

        public string Text { get; }

        public StringBuilder Output { get; }

        public string NewLine { get; }

        public string IndentUnit { get; }

        public FormatOptions Options { get; }

        /// <summary>
        /// The column every printed line is offset from: empty when formatting a whole document
        /// (the root starts at column 0), and the selected element's existing indentation when
        /// range-formatting one subtree in place.
        /// </summary>
        public string BaseIndent { get; }

        public string Slice(TextSpan span)
        {
            int start = Math.Clamp(span.Start, 0, Text.Length);
            int end = Math.Clamp(span.Start + span.Length, start, Text.Length);
            return Text.Substring(start, end - start);
        }
    }
}
