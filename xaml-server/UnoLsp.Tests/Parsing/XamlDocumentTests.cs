using UnoLsp.Parsing;
namespace UnoLsp.Tests.Parsing;

public class XamlDocumentTests
{
    private const string Sample = """
        <Page xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
              xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
              xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
              xmlns:android="http://uno.ui/android"
              mc:Ignorable="android">
          <Grid>
            <TextBlock x:Name="Title" Text="Hi" />
          </Grid>
        </Page>
        """;

    [Fact]
    public void Parses_root_element()
    {
        var doc = XamlDocument.Parse(Sample);
        Assert.Equal("Page", doc.RootElement!.Name);
    }

    [Fact]
    public void FindElementAt_returns_deepest_element()
    {
        var doc = XamlDocument.Parse(Sample);
        int offset = Sample.IndexOf("x:Name");
        Assert.Equal("TextBlock", doc.FindElementAt(offset)!.Name);
    }

    [Fact]
    public void Namespaces_merge_up_to_root_and_parse_ignorable()
    {
        var doc = XamlDocument.Parse(Sample);
        int offset = Sample.IndexOf("x:Name");
        var ns = doc.GetNamespaces(doc.FindElementAt(offset)!);
        Assert.Equal(UnoNamespaces.Presentation, ns.UriFor(""));
        Assert.Equal("http://uno.ui/android", ns.UriFor("android"));
        Assert.Contains("android", ns.IgnorablePrefixes);
    }

    [Fact]
    public void Tolerates_malformed_input()
    {
        var doc = XamlDocument.Parse("<Page><Grid><TextBlock Text=\"unclosed");
        Assert.NotNull(doc.Root);           // never throws
        Assert.Equal("Page", doc.RootElement?.Name);
    }

    [Fact]
    public void FindElementAt_inside_attribute_value_returns_owning_element()
    {
        var doc = XamlDocument.Parse(Sample);
        int offset = Sample.IndexOf("Title"); // inside the quoted value of x:Name="Title"
        Assert.Equal("TextBlock", doc.FindElementAt(offset)!.Name);
    }

    [Fact]
    public void Ignorable_resolves_against_its_own_elements_scope_not_the_query_scopes_rebound_prefix()
    {
        const string sample = """
            <Page xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
                  mc:Ignorable="shouldBeIgnorable">
              <Grid xmlns:mc="http://NOT-MARKUP-COMPAT">
                <TextBlock Text="Hi" />
              </Grid>
            </Page>
            """;
        var doc = XamlDocument.Parse(sample);
        int offset = sample.IndexOf("Text=\"Hi\"");
        var ns = doc.GetNamespaces(doc.FindElementAt(offset)!);

        // Page's own mc:Ignorable was valid when declared (Page's own xmlns:mc pointed at
        // markup-compatibility); Grid's later rebinding of "mc" must not erase it.
        Assert.Contains("shouldBeIgnorable", ns.IgnorablePrefixes);

        // But the query scope (inside Grid) still sees the rebound "mc" -> NOT-MARKUP-COMPAT,
        // since the prefix table itself keeps ordinary nearest-wins behavior.
        Assert.Equal("http://NOT-MARKUP-COMPAT", ns.UriFor("mc"));
    }
}
