using Microsoft.Language.Xml;
using UnoLsp.Parsing;

namespace UnoLsp.Tests.Parsing;

/// <summary>
/// The one shared "is this attribute an x: directive?" rule (<see cref="XamlDirectives"/>): the
/// prefix must resolve to the XAML namespace through the document's own declarations in scope,
/// and the literal "x" is accepted ONLY in a document that declares no xmlns at all.
/// </summary>
public class XamlDirectivesTests
{
    private const string Presentation = UnoNamespaces.Presentation;
    private const string Xaml = UnoNamespaces.Xaml;
    private const string MarkupCompat = UnoNamespaces.MarkupCompat;

    // The (namespaces-in-scope, attribute) pair for the ONE attribute in `text` spelled exactly
    // `qualifiedName` ("x:Name", "xmlns:x", "Text"), resolved at its own element - the shape every
    // production call site hands the helper.
    private static (XamlNamespaces Namespaces, XmlAttributeSyntax Attribute) AttributeNamed(string text, string qualifiedName)
    {
        var doc = XamlDocument.Parse(text);
        var matches = doc.Descendants()
            .SelectMany(element => element.Attributes.Select(attribute => (element, attribute)))
            .Where(pair => Qualified(pair.attribute) == qualifiedName)
            .ToList();

        var (owner, found) = Assert.Single(matches);
        return (doc.GetNamespaces(owner), found);
    }

    private static string Qualified(XmlAttributeSyntax attribute) =>
        attribute.NameNode.Prefix is { Length: > 0 } prefix
            ? prefix + ":" + attribute.NameNode.LocalName
            : attribute.NameNode.LocalName ?? string.Empty;

    private static string? DirectiveOf(string text, string qualifiedName)
    {
        var (namespaces, attribute) = AttributeNamed(text, qualifiedName);
        return XamlDirectives.DirectiveLocalName(namespaces, attribute);
    }

    private static XamlNamespaces NamespacesAt(string text, string qualifiedName) =>
        AttributeNamed(text, qualifiedName).Namespaces;

    // ---- The rule, case by case -------------------------------------------------------------

    [Fact]
    public void X_bound_to_the_xaml_namespace_is_a_directive()
    {
        string text =
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + Xaml + "\">\n" +
            "  <TextBlock x:Name=\"Title\" Text=\"Hi\" />\n" +
            "</Page>";

        Assert.Equal("Name", DirectiveOf(text, "x:Name"));
        Assert.Null(DirectiveOf(text, "Text"));

        var namespaces = NamespacesAt(text, "x:Name");
        Assert.True(XamlDirectives.IsXamlNamespacePrefix(namespaces, "x"));
        Assert.False(XamlDirectives.IsXamlNamespacePrefix(namespaces, string.Empty));
        Assert.False(XamlDirectives.IsXamlNamespacePrefix(namespaces, "y"));
    }

    [Fact]
    public void An_aliased_prefix_bound_to_the_xaml_namespace_is_recognized_and_the_unbound_literal_x_is_not()
    {
        string text =
            "<Page xmlns=\"" + Presentation + "\" xmlns:xx=\"" + Xaml + "\">\n" +
            "  <TextBlock xx:Name=\"Title\" x:Key=\"K\" />\n" +
            "</Page>";

        Assert.Equal("Name", DirectiveOf(text, "xx:Name"));
        // xmlns IS declared here, so the literal-x fallback is off and an unbound "x" is nothing.
        Assert.Null(DirectiveOf(text, "x:Key"));

        var namespaces = NamespacesAt(text, "xx:Name");
        Assert.True(XamlDirectives.IsXamlNamespacePrefix(namespaces, "xx"));
        Assert.False(XamlDirectives.IsXamlNamespacePrefix(namespaces, "x"));
    }

    [Fact]
    public void The_literal_x_is_accepted_when_the_document_declares_no_xmlns_at_all()
    {
        const string text = "<Grid><TextBlock x:Name=\"Title\" Name=\"Plain\" /></Grid>";

        Assert.Equal("Name", DirectiveOf(text, "x:Name"));
        // The fallback is about the PREFIX "x"; an unprefixed attribute is still not a directive.
        Assert.Null(DirectiveOf(text, "Name"));

        var namespaces = NamespacesAt(text, "x:Name");
        Assert.Empty(namespaces.PrefixToUri);
        Assert.True(XamlDirectives.IsXamlNamespacePrefix(namespaces, "x"));
        Assert.False(XamlDirectives.IsXamlNamespacePrefix(namespaces, string.Empty));
        Assert.False(XamlDirectives.IsXamlNamespacePrefix(namespaces, "y"));
    }

    [Fact]
    public void The_literal_x_is_NOT_accepted_when_other_xmlns_are_declared_but_x_is_unbound()
    {
        string text =
            "<Page xmlns=\"" + Presentation + "\">\n" +
            "  <TextBlock x:Name=\"Title\" />\n" +
            "</Page>";

        Assert.Null(DirectiveOf(text, "x:Name"));
        Assert.False(XamlDirectives.IsXamlNamespacePrefix(NamespacesAt(text, "x:Name"), "x"));
    }

    [Fact]
    public void A_prefix_bound_to_a_non_xaml_uri_is_not_a_directive_even_when_that_prefix_is_x()
    {
        string text =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"http://uno.ui/android\"\n" +
            "      xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\">\n" +
            "  <TextBlock x:Name=\"Title\" d:Name=\"Design\" />\n" +
            "</Page>";

        Assert.Null(DirectiveOf(text, "x:Name"));
        Assert.Null(DirectiveOf(text, "d:Name"));

        var namespaces = NamespacesAt(text, "x:Name");
        Assert.False(XamlDirectives.IsXamlNamespacePrefix(namespaces, "x"));
        Assert.False(XamlDirectives.IsXamlNamespacePrefix(namespaces, "d"));
    }

    // ---- "In scope" ---------------------------------------------------------------------------

    [Fact]
    public void Declarations_are_resolved_in_scope_so_an_ancestors_binding_counts_and_a_nearer_rebinding_wins()
    {
        string text =
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + Xaml + "\">\n" +
            "  <Grid><TextBlock x:Name=\"Outer\" /></Grid>\n" +
            "  <Grid xmlns:x=\"http://uno.ui/android\"><TextBlock x:Key=\"Inner\" /></Grid>\n" +
            "</Page>";

        Assert.Equal("Name", DirectiveOf(text, "x:Name"));
        Assert.Null(DirectiveOf(text, "x:Key"));
    }

    [Fact]
    public void The_no_xmlns_fallback_is_judged_in_scope_too()
    {
        const string text =
            "<Page>\n" +
            "  <TextBlock x:Name=\"Bare\" />\n" +
            "  <Grid xmlns:foo=\"urn:foo\"><TextBlock x:Key=\"Scoped\" /></Grid>\n" +
            "</Page>";

        // Nothing declared in scope at the first TextBlock: literal "x" counts.
        Assert.Equal("Name", DirectiveOf(text, "x:Name"));
        // SOME xmlns is declared in scope at the second one (foo, on its parent): the fallback is
        // off, and "x" is unbound.
        Assert.Null(DirectiveOf(text, "x:Key"));
    }

    // ---- DirectiveLocalName over the whole attribute zoo ------------------------------------

    [Fact]
    public void Every_xaml_directive_reports_its_local_name_and_nothing_else_does()
    {
        string text =
            "<Page x:Class=\"My.App.MainPage\"\n" +
            "      xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + Xaml + "\"\n" +
            "      xmlns:mc=\"" + MarkupCompat + "\"\n" +
            "      xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\"\n" +
            "      mc:Ignorable=\"d\"\n" +
            "      Tag=\"t\">\n" +
            "  <TextBlock x:Uid=\"U\" x:Name=\"N\" x:Key=\"K\" Text=\"x:Name\" d:Text=\"design\" />\n" +
            "</Page>";

        Assert.Equal("Class", DirectiveOf(text, "x:Class"));
        Assert.Equal("Uid", DirectiveOf(text, "x:Uid"));
        Assert.Equal("Name", DirectiveOf(text, "x:Name"));
        Assert.Equal("Key", DirectiveOf(text, "x:Key"));

        Assert.Null(DirectiveOf(text, "xmlns"));
        Assert.Null(DirectiveOf(text, "xmlns:x"));
        Assert.Null(DirectiveOf(text, "mc:Ignorable"));
        Assert.Null(DirectiveOf(text, "Tag"));
        Assert.Null(DirectiveOf(text, "Text"));
        Assert.Null(DirectiveOf(text, "d:Text"));
    }

    // ---- RootClassName ------------------------------------------------------------------------

    [Fact]
    public void RootClassName_is_the_root_elements_x_Class_under_the_same_rule()
    {
        Assert.Equal("My.App.MainPage", XamlDirectives.RootClassName(XamlDocument.Parse(
            "<Page x:Class=\"My.App.MainPage\" xmlns=\"" + Presentation + "\" xmlns:x=\"" + Xaml + "\" />")));

        // Aliased prefix.
        Assert.Equal("My.App.Other", XamlDirectives.RootClassName(XamlDocument.Parse(
            "<Page xx:Class=\"My.App.Other\" xmlns:xx=\"" + Xaml + "\" />")));

        // Bare snippet, no xmlns at all: literal x.
        Assert.Equal("Bare.Page", XamlDirectives.RootClassName(XamlDocument.Parse(
            "<Page x:Class=\"Bare.Page\" />")));

        // Other xmlns declared, x unbound: not a directive.
        Assert.Null(XamlDirectives.RootClassName(XamlDocument.Parse(
            "<Page x:Class=\"Nope\" xmlns=\"" + Presentation + "\" />")));
    }

    [Fact]
    public void RootClassName_ignores_a_non_root_x_Class_and_a_document_with_no_root()
    {
        Assert.Null(XamlDirectives.RootClassName(XamlDocument.Parse(
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + Xaml + "\"><Grid x:Class=\"Nested\" /></Page>")));

        Assert.Null(XamlDirectives.RootClassName(XamlDocument.Parse(string.Empty)));
        Assert.Null(XamlDirectives.RootClassName(XamlDocument.Parse("not xaml at all")));
    }
}
