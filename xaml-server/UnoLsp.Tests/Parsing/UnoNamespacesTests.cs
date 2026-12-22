using UnoLsp.Parsing;
namespace UnoLsp.Tests.Parsing;

public class UnoNamespacesTests
{
    [Theory]
    [InlineData("android")]
    [InlineData("ios")]
    [InlineData("not_win")]
    public void Excluded_prefixes(string p) => Assert.True(UnoNamespaces.IsExcludedOnWindowsPrefix(p));

    [Theory]
    [InlineData("win")]
    [InlineData("not_android")]
    public void Included_prefixes(string p) => Assert.True(UnoNamespaces.IsIncludedOnWindowsPrefix(p));

    [Fact]
    public void Clr_namespaces_from_using() =>
        Assert.Equal(new[] { "My.App.Controls" }, UnoNamespaces.ClrNamespacesFrom("using:My.App.Controls"));

    [Fact]
    public void Clr_namespaces_from_uno_hash_using() =>
        Assert.Equal(new[] { "A.B", "C.D" }, UnoNamespaces.ClrNamespacesFrom("http://uno.ui/android#using:A.B;C.D"));

    [Fact]
    public void Presentation_maps_to_default_set() =>
        Assert.Empty(UnoNamespaces.ClrNamespacesFrom(UnoNamespaces.Presentation));

    // The one predicate completion and diagnostics share for "is this a URI whose
    // types we are entitled to have an opinion about". The three standard URIs, every Uno
    // conditional URI, and anything naming a CLR namespace outright are known; a designer or
    // third-party vocabulary is not.
    [Theory]
    [InlineData(UnoNamespaces.Presentation)]
    [InlineData(UnoNamespaces.Xaml)]
    [InlineData(UnoNamespaces.MarkupCompat)]
    [InlineData("http://uno.ui/android")]
    [InlineData("http://uno.ui/not_win")]
    [InlineData("http://uno.ui/android#using:A.B;C.D")]
    [InlineData("using:My.App.Controls")]
    [InlineData("clr-namespace:My.App.Controls;assembly=My.App")]
    public void Known_xaml_namespace_uris(string uri) =>
        Assert.True(UnoNamespaces.IsKnownXamlNamespaceUri(uri));

    [Theory]
    [InlineData("http://schemas.microsoft.com/expression/blend/2008")]
    [InlineData("http://mycompany.com/controls")]
    [InlineData("urn:whatever")]
    [InlineData("")]
    [InlineData(null)]
    public void Unknown_xaml_namespace_uris(string? uri) =>
        Assert.False(UnoNamespaces.IsKnownXamlNamespaceUri(uri!));
}
