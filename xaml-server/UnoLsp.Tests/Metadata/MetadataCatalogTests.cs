using UnoLsp.Metadata;

namespace UnoLsp.Tests.Metadata;

/// <summary>
/// <see cref="MetadataCatalog.ResolveEnumType"/> - the ONE enum resolver the
/// diagnostics, semantic-token and completion paths share. Its whole job is to say yes only when
/// the answer is certain: an exact full-name hit, or an unqualified simple name that matches
/// exactly one WinUI/UWP enum. Everything else is a guess, and a guess here becomes a false
/// UNO0103 error on perfectly good code.
///
/// Hand-built <see cref="XamlTypeInfo"/>s rather than a compiled fixture, in the same style as
/// <see cref="ProjectContextTests"/>' regression catalogs: the shapes under test (a Microsoft/
/// Windows twin, two same-named enums in different WinUI namespaces) are about what the catalog
/// CONTAINS, not about how it was extracted.
/// </summary>
public class MetadataCatalogTests
{
    private static XamlTypeInfo Enum(string clrNamespace, string name, params string[] values)
    {
        var type = new XamlTypeInfo { Name = name, ClrNamespace = clrNamespace, IsEnum = true };
        type.EnumValues.AddRange(values);
        return type;
    }

    private static XamlTypeInfo Class(string clrNamespace, string name) =>
        new() { Name = name, ClrNamespace = clrNamespace };

    private static MetadataCatalog Catalog(params XamlTypeInfo[] types) => MetadataCatalog.FromTypes(types);

    [Fact]
    public void An_exact_full_name_resolves_to_that_enum()
    {
        var visibility = Enum("Microsoft.UI.Xaml", "Visibility", "Visible", "Collapsed");

        Assert.Same(visibility, Catalog(visibility).ResolveEnumType("Microsoft.UI.Xaml.Visibility"));
    }

    // An exact hit that isn't an enum is authoritative: a precisely-named type is not a candidate
    // for the fuzzy fallback below, however tempting a same-named enum elsewhere looks.
    [Fact]
    public void An_exact_full_name_that_is_not_an_enum_resolves_to_null()
    {
        var catalog = Catalog(
            Class("Microsoft.UI.Xaml.Controls", "Visibility"),
            Enum("Microsoft.UI.Xaml", "Visibility", "Visible", "Collapsed"));

        Assert.Null(catalog.ResolveEnumType("Microsoft.UI.Xaml.Controls.Visibility"));
    }

    [Fact]
    public void An_unqualified_simple_name_falls_back_to_the_one_WinUI_enum_that_matches()
    {
        var visibility = Enum("Microsoft.UI.Xaml", "Visibility", "Visible", "Collapsed");

        Assert.Same(visibility, Catalog(visibility).ResolveEnumType("Visibility"));
    }

    // A nullable source property ("Visibility? Fade") is exactly as identifiable as a plain one.
    [Fact]
    public void One_trailing_question_mark_is_stripped_before_either_lookup()
    {
        var visibility = Enum("Microsoft.UI.Xaml", "Visibility", "Visible", "Collapsed");
        var catalog = Catalog(visibility);

        Assert.Same(visibility, catalog.ResolveEnumType("Visibility?"));
        Assert.Same(visibility, catalog.ResolveEnumType("Microsoft.UI.Xaml.Visibility?"));
    }

    // Regression: a project-local enum with the same simple name as a WinUI one
    // is QUALIFIED, so it never reaches the fallback - it is not Microsoft.UI.Xaml.Visibility and
    // must not be validated as though it were.
    [Fact]
    public void A_qualified_name_the_catalog_does_not_know_resolves_to_null()
    {
        var catalog = Catalog(Enum("Microsoft.UI.Xaml", "Visibility", "Visible", "Collapsed"));

        Assert.Null(catalog.ResolveEnumType("Probe.Models.Visibility"));
        Assert.Null(catalog.ResolveEnumType("Mini.App.Controls.Visibility"));
    }

    [Fact]
    public void An_unqualified_name_matching_two_WinUI_enums_is_ambiguous_and_resolves_to_null()
    {
        var catalog = Catalog(
            Enum("Microsoft.UI.Xaml.Controls", "Mode", "Compact", "Expanded"),
            Enum("Microsoft.UI.Xaml.Media", "Mode", "Fast", "Slow"));

        Assert.Null(catalog.ResolveEnumType("Mode"));
    }

    // The Microsoft/Windows twin of the SAME enum is not a real ambiguity - a project that pulls in
    // a legacy UWP assembly alongside WinUI has both, and Microsoft.UI.Xaml is the one
    // ProjectContext.ResolveXmlNamespace prefers everywhere else.
    [Fact]
    public void The_Microsoft_and_Windows_twin_of_one_enum_resolves_to_the_Microsoft_one()
    {
        var winui = Enum("Microsoft.UI.Xaml", "Visibility", "Visible", "Collapsed");
        var uwp = Enum("Windows.UI.Xaml", "Visibility", "Visible", "Collapsed");

        Assert.Same(winui, Catalog(winui, uwp).ResolveEnumType("Visibility"));
        Assert.Same(winui, Catalog(uwp, winui).ResolveEnumType("Visibility")); // order-independent
    }

    [Fact]
    public void A_legacy_only_catalog_still_resolves_its_UWP_enum()
    {
        var uwp = Enum("Windows.UI.Xaml", "Visibility", "Visible", "Collapsed");

        Assert.Same(uwp, Catalog(uwp).ResolveEnumType("Visibility"));
    }

    [Fact]
    public void Two_UWP_enums_of_one_name_with_no_WinUI_twin_stay_ambiguous()
    {
        var catalog = Catalog(
            Enum("Windows.UI.Xaml.Controls", "Mode", "Compact"),
            Enum("Windows.UI.Xaml.Media", "Mode", "Fast"));

        Assert.Null(catalog.ResolveEnumType("Mode"));
    }

    // Outside the WinUI/UWP prefixes there is no by-simple-name search at all: the catalog has no
    // by-simple-name index, so the fallback has to be bounded to some namespace set, and those two
    // are the only ones this system names.
    [Fact]
    public void An_unqualified_name_matching_only_a_third_party_enum_resolves_to_null()
    {
        var catalog = Catalog(Enum("MyCompany.Toolkit", "Visibility", "Visible", "Collapsed"));

        Assert.Null(catalog.ResolveEnumType("Visibility"));
    }

    [Fact]
    public void Unknown_empty_and_null_type_texts_resolve_to_null()
    {
        var catalog = Catalog(Enum("Microsoft.UI.Xaml", "Visibility", "Visible", "Collapsed"));

        Assert.Null(catalog.ResolveEnumType("Nonesuch"));
        Assert.Null(catalog.ResolveEnumType(string.Empty));
        Assert.Null(catalog.ResolveEnumType("?"));
        Assert.Null(catalog.ResolveEnumType(null));
    }
}
