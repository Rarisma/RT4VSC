namespace UnoLsp.Parsing;

/// <summary>A half-open-on-the-left, inclusive-on-the-right document range: [Start, End].</summary>
public readonly record struct Span(int Start, int Length)
{
    public int End => Start + Length;

    public bool Contains(int o) => o >= Start && o <= End;
}

/// <summary>
/// A parsed <c>{Extension ...}</c> markup-extension expression. Always produced on a
/// best-effort basis: malformed input still yields a node (with <see cref="Errors"/>
/// populated) rather than throwing.
/// </summary>
public sealed class MarkupExtensionNode
{
    public required string Name { get; init; }          // e.g. "Binding", "x:Bind", "StaticResource"
    public required Span NameSpan { get; init; }
    public List<MarkupMember> Members { get; } = new();
    public List<string> Errors { get; } = new();
    public required Span FullSpan { get; init; }

    /// <summary>
    /// The deepest node (this node or a nested extension reachable through a member's
    /// <see cref="MarkupMember.NestedValue"/>) whose <see cref="FullSpan"/> contains
    /// <paramref name="offset"/>, or null if <paramref name="offset"/> falls outside this
    /// node's own <see cref="FullSpan"/> entirely.
    /// </summary>
    public MarkupExtensionNode? InnermostAt(int offset)
    {
        if (!FullSpan.Contains(offset))
        {
            return null;
        }

        foreach (var member in Members)
        {
            if (member.NestedValue is { } nested)
            {
                var found = nested.InnermostAt(offset);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return this;
    }
}

/// <summary>
/// One member of a markup extension: either positional (<see cref="Name"/> is null) or
/// named (<c>Name=Value</c>). The value is exactly one of a plain string
/// (<see cref="StringValue"/>) or a nested extension (<see cref="NestedValue"/>).
/// </summary>
public sealed class MarkupMember
{
    public string? Name { get; init; }                  // null => positional
    public Span? NameSpan { get; init; }
    public string? StringValue { get; init; }
    public MarkupExtensionNode? NestedValue { get; init; }
    public required Span ValueSpan { get; init; }
}

/// <summary>
/// Hand-rolled recursive-descent parser for XAML markup-extension strings
/// (<c>{Binding Path=Foo, Mode=TwoWay}</c> and similar). Never throws: any input, however
/// malformed, produces a best-effort <see cref="MarkupExtensionNode"/> with diagnostic
/// messages recorded in <see cref="MarkupExtensionNode.Errors"/> instead.
/// </summary>
public static class MarkupExtensionParser
{
    /// <summary>
    /// True iff <paramref name="value"/> opens a markup extension: it starts with
    /// <c>{</c> and is not the <c>{}</c> literal-brace escape. A lone <c>"{"</c> returns
    /// true — it is a malformed extension that <see cref="Parse"/> will report errors for.
    /// </summary>
    public static bool IsMarkupExtension(string value)
    {
        if (string.IsNullOrEmpty(value) || value[0] != '{')
        {
            return false;
        }

        // "{}" is the literal-brace escape sequence, not the start of an extension.
        return value.Length < 2 || value[1] != '}';
    }

    /// <summary>
    /// Parses <paramref name="value"/> as a markup extension. Returns null if
    /// <paramref name="value"/> is not a markup extension per <see cref="IsMarkupExtension"/>
    /// (an escape, or plain text). All spans in the result are document-absolute, computed as
    /// <paramref name="baseOffset"/> plus the offset within <paramref name="value"/>.
    /// </summary>
    public static MarkupExtensionNode? Parse(string value, int baseOffset)
    {
        if (!IsMarkupExtension(value))
        {
            return null;
        }

        int pos = 0;
        return ParseExtension(value, ref pos, baseOffset, depth: 1);
    }

    // Hard cap on markup-extension nesting depth. Recursion depth (ParseExtension ->
    // ParseMember -> ParseValue -> ParseExtension -> ...) is bounded by this constant, so
    // pathological input (e.g. thousands of consecutive '{') can never grow the call stack
    // past a small, fixed size — it degrades to a flat scan instead of a StackOverflowException,
    // which .NET cannot catch and would otherwise abort the whole process.
    private const int MaxNestingDepth = 64;

    // Assumes value[pos] == '{'. depth is 1 for the outermost extension, incrementing by one
    // for each nested extension.
    private static MarkupExtensionNode ParseExtension(string value, ref int pos, int baseOffset, int depth)
    {
        int openBrace = pos;
        pos++; // consume '{'

        SkipWhitespace(value, ref pos);
        int nameStart = pos;
        ReadName(value, ref pos);
        string name = value[nameStart..pos];
        var nameSpan = new Span(baseOffset + nameStart, name.Length);

        var errors = new List<string>();
        if (name.Length == 0)
        {
            errors.Add($"Expected a markup extension name at offset {baseOffset + nameStart}.");
        }

        var members = new List<MarkupMember>();

        while (true)
        {
            SkipWhitespace(value, ref pos);
            if (pos >= value.Length)
            {
                errors.Add("Unterminated markup extension: expected '}'.");
                break;
            }

            if (value[pos] == '}')
            {
                pos++;
                break;
            }

            int before = pos;
            var member = ParseMember(value, ref pos, baseOffset, errors, depth);
            if (member is not null)
            {
                members.Add(member);
            }

            if (pos == before)
            {
                // Safety net: guarantee forward progress on unanticipated input so a
                // malformed extension can never hang the parser in an infinite loop.
                errors.Add($"Unexpected character '{value[pos]}' at offset {baseOffset + pos}.");
                pos++;
            }

            SkipWhitespace(value, ref pos);
            if (pos < value.Length && value[pos] == ',')
            {
                pos++;
            }
        }

        var fullSpan = new Span(baseOffset + openBrace, pos - openBrace);

        var node = new MarkupExtensionNode
        {
            Name = name,
            NameSpan = nameSpan,
            FullSpan = fullSpan,
        };
        foreach (var member in members)
        {
            node.Members.Add(member);
        }
        foreach (var error in errors)
        {
            node.Errors.Add(error);
        }

        return node;
    }

    // Parses one comma-separated member: a bare/positional value, or "Name=Value". Always
    // advances pos by at least one character.
    private static MarkupMember ParseMember(string value, ref int pos, int baseOffset, List<string> errors, int depth)
    {
        SkipWhitespace(value, ref pos);

        // A member can't be named if it opens with a nested extension or a quoted string —
        // names are plain identifiers — so those are always positional values.
        if (pos < value.Length && (value[pos] == '{' || value[pos] == '\''))
        {
            var (str, nested, span) = ParseValue(value, ref pos, baseOffset, errors, depth);
            return new MarkupMember { Name = null, NameSpan = null, StringValue = str, NestedValue = nested, ValueSpan = span };
        }

        // Read the leading token up to the first depth-0 ',', '=', or '}'.
        int tokenStart = pos;
        while (pos < value.Length && value[pos] != ',' && value[pos] != '=' && value[pos] != '}')
        {
            pos++;
        }

        string token = value[tokenStart..pos].TrimEnd();
        var tokenSpan = new Span(baseOffset + tokenStart, token.Length);

        if (pos < value.Length && value[pos] == '=')
        {
            // Named member: everything up to '=' is the name, everything from there to the
            // next depth-0 ',' or '}' is the value — a later '=' inside the value (e.g.
            // "ConverterParameter=a=b") does not re-split it.
            if (token.Length == 0)
            {
                errors.Add($"Expected a member name before '=' at offset {baseOffset + tokenStart}.");
            }

            pos++; // consume '='
            var (str, nested, span) = ParseValue(value, ref pos, baseOffset, errors, depth);
            return new MarkupMember { Name = token, NameSpan = tokenSpan, StringValue = str, NestedValue = nested, ValueSpan = span };
        }

        // No '=' before the next ',' or '}': the whole (trimmed) token is a positional value.
        return new MarkupMember { Name = null, NameSpan = null, StringValue = token, NestedValue = null, ValueSpan = tokenSpan };
    }

    // Parses a member's value: a nested extension, a quoted string, or a bare token running
    // up to the next depth-0 ',' or '}' (does not stop on '='). depth is the nesting depth of
    // the extension this value's member belongs to.
    private static (string? StringValue, MarkupExtensionNode? Nested, Span Span) ParseValue(
        string value, ref int pos, int baseOffset, List<string> errors, int depth)
    {
        SkipWhitespace(value, ref pos);

        if (pos >= value.Length)
        {
            return (string.Empty, null, new Span(baseOffset + pos, 0));
        }

        // "{}" escape inside a member value (StringFormat={}{0:N2} %): everything after it is
        // literal text. Braces in that text are balanced literals (the "{0:N2}" placeholder), so
        // the value runs to the first ',' or '}' at brace depth zero.
        if (value[pos] == '{' && pos + 1 < value.Length && value[pos + 1] == '}')
        {
            int escapedStart = pos;
            pos += 2;
            int braceDepth = 0;
            while (pos < value.Length)
            {
                char c = value[pos];
                if (c == '{')
                {
                    braceDepth++;
                }
                else if (c == '}')
                {
                    if (braceDepth == 0)
                    {
                        break;
                    }

                    braceDepth--;
                }
                else if (c == ',' && braceDepth == 0)
                {
                    break;
                }

                pos++;
            }

            string literal = value[escapedStart..pos].TrimEnd();
            return (literal, null, new Span(baseOffset + escapedStart, literal.Length));
        }

        if (value[pos] == '{')
        {
            if (depth < MaxNestingDepth)
            {
                var nested = ParseExtension(value, ref pos, baseOffset, depth + 1);
                return (null, nested, nested.FullSpan);
            }

            // At the cap: do not recurse any further (that's exactly what would blow the
            // stack on pathological input). Record the problem and fall through to the plain
            // bare-token scan below, which treats the rest of this value — including any
            // further '{' characters — as literal text instead of structure.
            errors.Add(
                $"Markup extension nesting too deep (limit {MaxNestingDepth}) at offset {baseOffset + pos}; " +
                "further nested markup extensions were not parsed.");
        }
        else if (value[pos] == '\'')
        {
            var (content, span) = ReadQuoted(value, ref pos, baseOffset, errors);
            return (content, null, span);
        }

        int start = pos;
        while (pos < value.Length && value[pos] != ',' && value[pos] != '}')
        {
            pos++;
        }

        string token = value[start..pos].TrimEnd();
        var tokenSpan = new Span(baseOffset + start, token.Length);
        return (token, null, tokenSpan);
    }

    // Assumes value[pos] == '\''. The returned span covers just the unquoted content.
    private static (string Content, Span Span) ReadQuoted(string value, ref int pos, int baseOffset, List<string> errors)
    {
        pos++; // consume opening quote
        int contentStart = pos;
        while (pos < value.Length && value[pos] != '\'')
        {
            pos++;
        }

        string content = value[contentStart..pos];
        var span = new Span(baseOffset + contentStart, content.Length);

        if (pos >= value.Length)
        {
            errors.Add($"Unterminated quoted value starting at offset {baseOffset + contentStart}.");
        }
        else
        {
            pos++; // consume closing quote
        }

        return (content, span);
    }

    // [A-Za-z_][\w]*(:[A-Za-z_][\w]*)? — leaves pos unchanged (empty name) if it doesn't match.
    private static void ReadName(string value, ref int pos)
    {
        if (pos >= value.Length || !IsNameStart(value[pos]))
        {
            return;
        }

        pos++;
        while (pos < value.Length && IsNameChar(value[pos]))
        {
            pos++;
        }

        if (pos < value.Length && value[pos] == ':' && pos + 1 < value.Length && IsNameStart(value[pos + 1]))
        {
            pos++; // consume ':'
            pos++; // consume the second segment's first character
            while (pos < value.Length && IsNameChar(value[pos]))
            {
                pos++;
            }
        }
    }

    private static bool IsNameStart(char c) => char.IsLetter(c) || c == '_';

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static void SkipWhitespace(string value, ref int pos)
    {
        while (pos < value.Length && char.IsWhiteSpace(value[pos]))
        {
            pos++;
        }
    }
}
