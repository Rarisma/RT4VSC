using UnoLsp.Features.Symbols;
using UnoLsp.Parsing;
namespace UnoLsp.Tests.Features;

public class DocumentSymbolTests
{
    [Fact]
    public void Builds_nested_tree_with_names()
    {
        var doc = XamlDocument.Parse(
            "<Page xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" +
            "<Grid><TextBlock x:Name=\"Title\" /></Grid></Page>");
        var syms = DocumentSymbolBuilder.Build(doc);
        var page = Assert.Single(syms);
        Assert.Equal("Page", page.Name);
        var grid = Assert.Single(page.Children);
        var tb = Assert.Single(grid.Children);
        Assert.Equal("TextBlock", tb.Name);
        Assert.Equal("Title", tb.Detail);
    }

    [Fact]
    public void Property_element_nests_between_its_owner_and_its_own_children()
    {
        // Grid.RowDefinitions is a property-element node (Descendants() yields it
        // alongside object elements, distinguished by the '.' in its name) - the builder must
        // nest it as a normal child of Grid, with RowDefinition nested under IT in turn, rather
        // than flattening it away or treating it as a sibling of Grid.
        var doc = XamlDocument.Parse(
            "<Grid><Grid.RowDefinitions><RowDefinition/></Grid.RowDefinitions></Grid>");
        var syms = DocumentSymbolBuilder.Build(doc);

        var grid = Assert.Single(syms);
        Assert.Equal("Grid", grid.Name);

        var rowDefinitions = Assert.Single(grid.Children);
        Assert.Equal("Grid.RowDefinitions", rowDefinitions.Name);

        var rowDefinition = Assert.Single(rowDefinitions.Children);
        Assert.Equal("RowDefinition", rowDefinition.Name);
        Assert.Empty(rowDefinition.Children);
    }

    [Fact]
    public void Malformed_document_still_returns_a_tree_without_throwing()
    {
        // Tolerant parsing: an unclosed tag never throws, and always yields at least a
        // partial, still-nested tree - the builder must not throw either, and must not flatten
        // the recovered structure just because it's incomplete.
        var doc = XamlDocument.Parse("<Page><Grid><TextBlock Text=\"unclosed");

        var syms = DocumentSymbolBuilder.Build(doc);

        var page = Assert.Single(syms);
        Assert.Equal("Page", page.Name);
        var grid = Assert.Single(page.Children);
        Assert.Equal("Grid", grid.Name);
        var textBlock = Assert.Single(grid.Children);
        Assert.Equal("TextBlock", textBlock.Name);
    }

    [Fact]
    public void Resource_dictionary_entry_shows_its_x_Key_as_Detail()
    {
        var doc = XamlDocument.Parse(
            "<ResourceDictionary xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" +
            "<SolidColorBrush x:Key=\"AccentBrush\" Color=\"Red\" />" +
            "</ResourceDictionary>");

        var syms = DocumentSymbolBuilder.Build(doc);

        var dictionary = Assert.Single(syms);
        var brush = Assert.Single(dictionary.Children);
        Assert.Equal("SolidColorBrush", brush.Name);
        Assert.Equal("AccentBrush", brush.Detail);
    }
}
