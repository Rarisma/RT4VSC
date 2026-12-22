using UnoLsp.Parsing;
namespace UnoLsp.Tests.Parsing;

public class MarkupExtensionParserTests
{
    [Fact]
    public void Escape_is_not_markup_extension()
    {
        Assert.False(MarkupExtensionParser.IsMarkupExtension("{}"));
        Assert.False(MarkupExtensionParser.IsMarkupExtension("{}literal { brace"));
        Assert.True(MarkupExtensionParser.IsMarkupExtension("{Binding Title}"));
    }

    [Fact]
    public void Parses_positional_and_named_members()
    {
        var n = MarkupExtensionParser.Parse("{Binding Title, Mode=TwoWay}", 0)!;
        Assert.Equal("Binding", n.Name);
        Assert.Equal(2, n.Members.Count);
        Assert.Null(n.Members[0].Name);
        Assert.Equal("Title", n.Members[0].StringValue);
        Assert.Equal("Mode", n.Members[1].Name);
        Assert.Equal("TwoWay", n.Members[1].StringValue);
    }

    [Fact]
    public void Parses_nested_extensions()
    {
        var n = MarkupExtensionParser.Parse("{Binding Source={StaticResource Locator}, Path=Main}", 0)!;
        Assert.Equal("StaticResource", n.Members[0].NestedValue!.Name);
        Assert.Equal("Locator", n.Members[0].NestedValue!.Members[0].StringValue);
        Assert.Equal("Path", n.Members[1].Name);
    }

    [Fact]
    public void Prefixed_name_and_spans()
    {
        var n = MarkupExtensionParser.Parse("{x:Bind ViewModel.Title}", 10)!;
        Assert.Equal("x:Bind", n.Name);
        Assert.Equal(11, n.NameSpan.Start);          // baseOffset 10 + 1 for '{'
        Assert.Equal("x:Bind".Length, n.NameSpan.Length);
    }

    [Fact]
    public void Unclosed_extension_reports_error_not_throw()
    {
        var n = MarkupExtensionParser.Parse("{Binding Title", 0)!;
        Assert.NotEmpty(n.Errors);
        Assert.Equal("Binding", n.Name);
    }

    [Fact]
    public void InnermostAt_finds_nested_node()
    {
        var s = "{Binding Source={StaticResource Locator}}";
        var n = MarkupExtensionParser.Parse(s, 0)!;
        Assert.Equal("StaticResource", n.InnermostAt(s.IndexOf("Locator"))!.Name);
    }

    // --- Edge cases ---

    [Fact]
    public void Equals_inside_value_does_not_resplit()
    {
        var n = MarkupExtensionParser.Parse("{Binding ConverterParameter=a=b, Mode=OneWay}", 0)!;
        Assert.Equal(2, n.Members.Count);
        Assert.Equal("ConverterParameter", n.Members[0].Name);
        Assert.Equal("a=b", n.Members[0].StringValue);
        Assert.Equal("Mode", n.Members[1].Name);
        Assert.Equal("OneWay", n.Members[1].StringValue);
    }

    [Fact]
    public void Quoted_positional_value_is_unquoted()
    {
        var n = MarkupExtensionParser.Parse("{StaticResource 'my key'}", 0)!;
        Assert.Single(n.Members);
        Assert.Null(n.Members[0].Name);
        Assert.Equal("my key", n.Members[0].StringValue);
    }

    [Fact]
    public void Non_markup_extension_strings_return_null()
    {
        Assert.Null(MarkupExtensionParser.Parse("plain text", 0));
        Assert.Null(MarkupExtensionParser.Parse("{}escaped", 0));
    }

    [Fact]
    public void Trailing_comma_does_not_crash()
    {
        var n = MarkupExtensionParser.Parse("{Binding Title,}", 0)!;
        Assert.Equal("Binding", n.Name);
        Assert.Equal("Title", n.Members[0].StringValue);
        // Trailing empty member after the comma is skipped rather than reported as an error.
        Assert.Single(n.Members);
    }

    // --- Unbounded mutual recursion (ParseExtension <-> ParseMember/ParseValue)
    // could StackOverflowException on pathological input, aborting the whole process. ---

    [Fact]
    public void Extreme_nesting_does_not_crash_and_reports_too_deep_error()
    {
        var input = new string('{', 20_000);

        var node = MarkupExtensionParser.Parse(input, 0);

        Assert.NotNull(node);

        // Walk the chain of nested extensions (each has at most one member here) collecting
        // every error in the tree; somewhere the depth cap must have kicked in.
        var allErrors = new List<string>();
        var current = node;
        while (current is not null)
        {
            allErrors.AddRange(current.Errors);
            current = current.Members.Count > 0 ? current.Members[0].NestedValue : null;
        }

        Assert.Contains(allErrors, e => e.Contains("nesting too deep", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Deep_but_reasonable_nesting_parses_fully_without_cap_interference()
    {
        // 10 levels of nesting is well within the 64-level cap; must parse exactly, no
        // "too deep" error anywhere, and the innermost value must still be reachable.
        const int levels = 10;
        string opens = string.Concat(Enumerable.Range(0, levels).Select(i => $"{{Ext{i} A="));
        string closes = new string('}', levels);

        var node = MarkupExtensionParser.Parse(opens + "Innermost" + closes, 0)!;

        var current = node;
        for (int i = 0; i < levels; i++)
        {
            Assert.Equal($"Ext{i}", current.Name);
            Assert.Empty(current.Errors);
            Assert.Single(current.Members);

            if (i < levels - 1)
            {
                Assert.NotNull(current.Members[0].NestedValue);
                current = current.Members[0].NestedValue!;
            }
            else
            {
                Assert.Equal("Innermost", current.Members[0].StringValue);
            }
        }
    }
}
