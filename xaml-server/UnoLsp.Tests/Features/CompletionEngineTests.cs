using UnoLsp.Features.Completion;
using UnoLsp.Metadata;
using UnoLsp.Parsing;
using UnoLsp.Tests.Metadata;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The completion engine's rules, exercised against the
/// miniproject fixture (source-only `Mini.App.Controls.Badge`, resource keys, `x:Class`) plus the
/// synthetic WinUI catalog from <see cref="TestCatalogs.WinUi"/>.
/// </summary>
public class CompletionEngineTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    // A restored project: the miniproject fixture's source/XAML indexes plus the synthetic
    // WinUI catalog standing in for the assemblies a real restore would have produced.
    private static readonly Lazy<ProjectContext> LazyRestored = new(() =>
    {
        var context = BuildMiniproject();
        context.Assemblies = TestCatalogs.WinUi;
        return context;
    });

    // The same project one rung down the degradation ladder: no restore, so Assemblies is null.
    private static readonly Lazy<ProjectContext> LazyDegraded = new(BuildMiniproject);

    // Built directly rather than through WorkspaceIndexer: the engine consumes only Sources, Xaml
    // and Assemblies, and WorkspaceIndexer's own discovery/scan behavior has its own test suite.
    private static ProjectContext BuildMiniproject() => new()
    {
        CsprojPath = Path.Combine(MiniprojectFixture.FixtureRoot, "Mini.csproj"),
        RootNamespace = "Mini.App",
        Sources = SourceIndex.Scan(MiniprojectFixture.FixtureFiles("*.cs")),
        Xaml = XamlIndex.Scan(MiniprojectFixture.FixtureFiles("*.xaml")),
    };

    private static string Doc(string body) =>
        "<Page x:Class=\"Mini.App.MainPage\"\n" +
        "      xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:controls=\"using:Mini.App.Controls\"\n" +
        "      xmlns:android=\"http://uno.ui/android\">\n" +
        body + "\n</Page>";

    private static int After(string text, string marker) =>
        text.IndexOf(marker, StringComparison.Ordinal) + marker.Length;

    private static IReadOnlyList<CompletionItemModel> Complete(string text, string marker, ProjectContext? project) =>
        new CompletionEngine(project).GetCompletions(XamlDocument.Parse(text), After(text, marker));

    private static IReadOnlyList<CompletionItemModel> Restored(string text, string marker) =>
        Complete(text, marker, LazyRestored.Value);

    private static string[] Labels(IEnumerable<CompletionItemModel> items) =>
        items.Select(i => i.Label).ToArray();

    // ---- Element names -----------------------------------------------------------

    [Fact]
    public void Element_names_come_from_the_default_xmlns_set_and_exclude_abstract_types()
    {
        var text = Doc("  <Grid>\n    <\n  </Grid>");

        var labels = Labels(Restored(text, "    <"));

        Assert.Contains("TextBlock", labels);
        Assert.Contains("Grid", labels);
        Assert.Contains("Control", labels);
        Assert.DoesNotContain("Panel", labels); // abstract
    }

    [Fact]
    public void Element_names_include_property_element_candidates_for_the_parent()
    {
        var text = Doc("  <Grid>\n    <\n  </Grid>");

        var items = Restored(text, "    <");

        var rowDefinitions = Assert.Single(items, i => i.Label == "Grid.RowDefinitions");
        Assert.Equal(CompletionItemModelKind.Property, rowDefinitions.Kind);
        Assert.Equal("Grid.RowDefinitions", rowDefinitions.InsertText);
        // Primitive-typed properties are not property-element candidates.
        Assert.DoesNotContain("Grid.Width", Labels(items));
    }

    // Enum types are excluded from element candidates (the real WinUI namespace set carries
    // hundreds of them). Their VALUES still complete where an enum is actually typed.
    [Fact]
    public void Enum_types_are_not_element_candidates_but_their_values_still_complete()
    {
        var elementLabels = Labels(Restored(Doc("  <Grid>\n    <\n  </Grid>"), "    <"));

        Assert.DoesNotContain("Visibility", elementLabels);
        Assert.Contains("TextBlock", elementLabels); // the filter didn't just empty the list

        Assert.Equal(
            new[] { "Visible", "Collapsed" },
            Labels(Restored(Doc("  <TextBlock Visibility=\"\" />"), "Visibility=\"")));
    }

    [Fact]
    public void Element_names_are_returned_whole_even_when_a_partial_name_is_typed()
    {
        var text = Doc("  <Grid>\n    <Tex\n  </Grid>");

        // Filtering on the typed prefix is the client's job; the engine returns the full set.
        Assert.Contains("TextBlock", Labels(Restored(text, "    <Tex")));
    }

    [Fact]
    public void Element_names_under_a_clr_namespace_prefix_come_from_the_source_index()
    {
        var text = Doc("  <Grid>\n    <controls:\n  </Grid>");

        var labels = Labels(Restored(text, "<controls:"));

        Assert.Contains("Badge", labels);
        Assert.DoesNotContain("TextBlock", labels);
    }

    // The client's word range: language-configuration's wordPattern includes ':' and '.', so at
    // "<controls:Ba|" VS Code's current word is "controls:Ba". A bare "Badge" would be filtered out,
    // and would clobber the typed prefix if it survived - so prefixed candidates filter and insert
    // as the full spelling.
    [Fact]
    public void A_typed_prefix_makes_element_items_filter_and_insert_the_full_spelling()
    {
        var text = Doc("  <Grid>\n    <controls:Ba\n  </Grid>");

        var badge = Assert.Single(Restored(text, "<controls:Ba"), i => i.Label == "Badge");

        Assert.Equal("controls:Badge", badge.InsertText);
        Assert.Equal("controls:Badge", badge.FilterText);
    }

    [Fact]
    public void An_unprefixed_element_item_inserts_bare_and_sets_no_filter_text()
    {
        var text = Doc("  <Grid>\n    <Tex\n  </Grid>");

        var textBlock = Assert.Single(Restored(text, "    <Tex"), i => i.Label == "TextBlock");

        Assert.Equal("TextBlock", textBlock.InsertText);
        Assert.Null(textBlock.FilterText);
    }

    // The XAML namespace's object elements are the primitives, not the control library
    // (ProjectContext resolves its URI to the WinUI default set, which would be all wrong here).
    [Fact]
    public void The_xaml_namespace_completes_primitives_not_the_control_library()
    {
        var text = Doc("  <Grid>\n    <x:\n  </Grid>");

        var items = Restored(text, "    <x:");
        var labels = Labels(items);

        Assert.Equal(new[] { "x:String", "x:Double", "x:Boolean", "x:Int32", "x:Object" }, labels);
        Assert.All(items, i => Assert.Equal(CompletionItemModelKind.Element, i.Kind));
        Assert.Equal("x:String", items[0].InsertText);
        Assert.Equal("x:String", items[0].FilterText);
    }

    [Fact]
    public void The_markup_compatibility_namespace_completes_no_elements()
    {
        var text =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\">\n" +
            "  <Grid>\n    <mc:\n  </Grid>\n</Page>";

        Assert.Empty(Restored(text, "    <mc:"));
    }

    // ---- Attribute names ---------------------------------------------------------

    [Fact]
    public void Attribute_names_include_declared_inherited_attached_event_and_directive_entries()
    {
        var text = Doc("  <TextBlock  />");

        var items = Restored(text, "<TextBlock ");
        var labels = Labels(items);

        Assert.Contains("Text", labels);                                    // declared
        Assert.Contains("Width", labels);                                   // inherited
        Assert.Contains("Grid.Row", labels);                                // attached
        Assert.Contains("x:Name", labels);
        Assert.Contains("x:Key", labels);
        Assert.Contains("x:Uid", labels);
        Assert.Contains("x:Load", labels);
        Assert.Contains("xmlns:", labels);
        Assert.DoesNotContain("x:Class", labels);                           // not the root element

        Assert.Equal(CompletionItemModelKind.Property, items.Single(i => i.Label == "Text").Kind);
        Assert.Equal(CompletionItemModelKind.Event, items.Single(i => i.Label == "Tapped").Kind);
        Assert.Equal(CompletionItemModelKind.AttachedProperty, items.Single(i => i.Label == "Grid.Row").Kind);
        Assert.Equal(CompletionItemModelKind.Namespace, items.Single(i => i.Label == "xmlns:").Kind);
    }

    [Fact]
    public void X_class_is_offered_only_on_the_root_element()
    {
        var text = "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\" >\n  <TextBlock />\n</Page>";

        var labels = Labels(Restored(text, "\" "));

        Assert.Contains("x:Class", labels);
        Assert.Contains("x:Name", labels);
    }

    // An attached property declared by the project's own source (Badge's
    // DependencyProperty.RegisterAttached("Pulse", ...)) never reaches the assembly catalog, so it
    // has to be unioned in from the source index - and spelled with the prefix that actually
    // reaches it, since a bare "Badge.Pulse" is a spelling this engine's own resolver rejects.
    [Fact]
    public void Source_declared_attached_properties_are_offered_with_their_binding_prefix()
    {
        var text = Doc("  <TextBlock  />");
        var items = Restored(text, "<TextBlock ");

        var item = Assert.Single(items, i => i.Label == "controls:Badge.Pulse");

        Assert.Equal(CompletionItemModelKind.AttachedProperty, item.Kind);
        Assert.Equal("controls:Badge.Pulse", item.InsertText);
        Assert.DoesNotContain("Badge.Pulse", Labels(items)); // no unqualified variant survives
    }

    [Fact]
    public void Source_declared_attached_properties_are_offered_without_a_restore()
    {
        var text = Doc("  <TextBlock  />");

        Assert.Contains("controls:Badge.Pulse", Labels(Complete(text, "<TextBlock ", LazyDegraded.Value)));
    }

    // Catalog owners reached by the DEFAULT xmlns keep the unqualified spelling - that is the
    // spelling that resolves for them.
    [Fact]
    public void Catalog_attached_properties_under_the_default_xmlns_stay_unqualified()
    {
        var text = Doc("  <TextBlock  />");

        var labels = Labels(Restored(text, "<TextBlock "));

        Assert.Contains("Grid.Row", labels);
        Assert.DoesNotContain("controls:Grid.Row", labels);
    }

    // An owner no bound prefix reaches must not be offered at all: the spelling would not resolve.
    [Fact]
    public void Attached_properties_whose_owner_has_no_bound_prefix_are_skipped()
    {
        var text =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <TextBlock  />\n</Page>";

        // No "using:Mini.App.Controls" prefix is declared here, so Badge is unreachable.
        Assert.DoesNotContain("Badge.Pulse", Labels(Restored(text, "<TextBlock ")));
        Assert.DoesNotContain("controls:Badge.Pulse", Labels(Restored(text, "<TextBlock ")));
    }

    [Fact]
    public void Duplicate_suppression_matches_the_prefixed_attached_spelling()
    {
        var text = Doc("  <TextBlock controls:Badge.Pulse=\"True\"  />");

        var labels = Labels(Restored(text, "controls:Badge.Pulse=\"True\" "));

        Assert.DoesNotContain("controls:Badge.Pulse", labels);
        Assert.Contains("Grid.Row", labels);
    }

    // Property elements name a member of the PARENT's type, so they take the parent's prefix.
    [Fact]
    public void Property_element_candidates_take_the_parent_elements_prefix()
    {
        var text = Doc("  <controls:Badge>\n    <\n  </controls:Badge>");

        var items = Restored(text, "    <");
        var labels = Labels(items);

        Assert.Contains("controls:Badge.Label", labels);
        Assert.DoesNotContain("Badge.Label", labels); // no unqualified variant survives
        Assert.Equal("controls:Badge.Label", items.Single(i => i.Label == "controls:Badge.Label").InsertText);
    }

    // The Owner.Name attached path resolves enum-typed values, not just bools.
    [Fact]
    public void Enum_typed_attached_property_completes_its_members()
    {
        var text = Doc("  <TextBlock Grid.Dock=\"\" />");

        Assert.Equal(
            new[] { "Left", "Top", "Right", "Bottom" },
            Labels(Restored(text, "Grid.Dock=\"")));
    }

    [Fact]
    public void Attributes_already_present_on_the_element_are_not_offered_again()
    {
        var text = Doc("  <TextBlock Text=\"a\"  />");

        var labels = Labels(Restored(text, "Text=\"a\" "));

        Assert.DoesNotContain("Text", labels);
        Assert.Contains("Width", labels);
    }

    [Fact]
    public void Directives_already_present_on_the_root_are_not_offered_again()
    {
        var text = Doc("  <TextBlock />");

        var labels = Labels(Restored(text, "x:Class=\"Mini.App.MainPage\""));

        Assert.DoesNotContain("x:Class", labels);
        Assert.Contains("x:Name", labels);
    }

    [Fact]
    public void The_attribute_being_typed_is_not_treated_as_already_present()
    {
        // Half-typed: "Tex" parses as an attribute named "Tex".
        Assert.Contains("Text", Labels(Restored(Doc("  <TextBlock Tex />"), "<TextBlock Tex")));

        // Fully typed, no value yet: "Text" parses as an attribute named "Text", and suppressing
        // it as "already present" would make the entry vanish from under the caret that typed it.
        Assert.Contains("Text", Labels(Restored(Doc("  <TextBlock Text />"), "<TextBlock Text")));
    }

    [Fact]
    public void Attribute_names_of_a_source_only_type_come_from_the_source_index()
    {
        var text = Doc("  <controls:Badge  />");

        var labels = Labels(Restored(text, "<controls:Badge "));

        Assert.Contains("Label", labels);
        Assert.Contains("Count", labels);
    }

    [Fact]
    public void Attribute_names_of_a_source_only_type_work_without_a_restore()
    {
        var text = Doc("  <controls:Badge  />");

        var labels = Labels(Complete(text, "<controls:Badge ", LazyDegraded.Value));

        Assert.Contains("Label", labels);
        Assert.Contains("x:Name", labels);
        Assert.DoesNotContain("Grid.Row", labels); // no catalog, so no attached properties
    }

    // ---- Attribute values --------------------------------------------------------

    [Fact]
    public void Enum_typed_attribute_completes_its_members()
    {
        var text = Doc("  <TextBlock Visibility=\"\" />");

        var items = Restored(text, "Visibility=\"");

        Assert.Equal(new[] { "Visible", "Collapsed" }, Labels(items));
        Assert.All(items, i => Assert.Equal(CompletionItemModelKind.EnumValue, i.Kind));
    }

    [Fact]
    public void Bool_typed_attribute_completes_true_and_false()
    {
        var text = Doc("  <TextBlock IsHitTestVisible=\"\" />");

        Assert.Equal(new[] { "True", "False" }, Labels(Restored(text, "IsHitTestVisible=\"")));
    }

    [Fact]
    public void Bool_typed_attached_property_completes_true_and_false()
    {
        var text = Doc("  <TextBlock Grid.IsSticky=\"\" />");

        Assert.Equal(new[] { "True", "False" }, Labels(Restored(text, "Grid.IsSticky=\"")));
    }

    [Fact]
    public void Non_enum_non_bool_attribute_value_is_silent()
    {
        var text = Doc("  <TextBlock Text=\"\" />");

        Assert.Empty(Restored(text, "Text=\""));
    }

    // A SOURCE-declared member carries its verbatim syntactic type text, so
    // the catalog can't resolve "Visibility" by full name - but MetadataCatalog.ResolveEnumType
    // can, and it is now the one resolver the analyzer, the classifier and this engine share. A
    // literal the analyzer would validate is therefore one this engine offers values for.
    // TestCatalogs.GaugeSource: Fade is "Visibility", Foreign is "Probe.Models.Visibility".
    private static readonly Lazy<ProjectContext> LazyGauge =
        new(() => TestCatalogs.ProjectFrom(TestCatalogs.WinUi, ("Gauge.cs", TestCatalogs.GaugeSource)));

    [Fact]
    public void Source_member_typed_with_an_unqualified_enum_name_completes_its_members()
    {
        var text = Doc("  <controls:Gauge Fade=\"\" />");

        var items = Complete(text, "Fade=\"", LazyGauge.Value);

        Assert.Equal(new[] { "Visible", "Collapsed" }, Labels(items));
        Assert.All(items, i => Assert.Equal(CompletionItemModelKind.EnumValue, i.Kind));
    }

    // The other half of the same rule: a qualified name the catalog does not know is this
    // project's own type, not WinUI's same-named enum, and offering WinUI's members there would be
    // the completion-side spelling of the false UNO0103 this wave removed.
    [Fact]
    public void Source_member_typed_with_a_qualified_non_catalog_enum_name_completes_nothing()
    {
        var text = Doc("  <controls:Gauge Foreign=\"\" />");

        Assert.Empty(Complete(text, "Foreign=\"", LazyGauge.Value));
    }

    // ---- Element type resolution -------------------------------------------------

    [Fact]
    public void An_uno_conditional_prefix_resolves_to_the_same_set_as_the_default_xmlns()
    {
        var text = Doc("  <Grid>\n    <android:\n  </Grid>");

        Assert.Contains("TextBlock", Labels(Restored(text, "<android:")));
    }

    [Fact]
    public void An_uno_conditional_prefixed_element_still_resolves_its_attributes()
    {
        var text = Doc("  <android:TextBlock  />");

        Assert.Contains("Text", Labels(Restored(text, "<android:TextBlock ")));
    }

    [Fact]
    public void An_undeclared_prefix_completes_nothing()
    {
        var text = Doc("  <Grid>\n    <zzz:\n  </Grid>");

        Assert.Empty(Restored(text, "<zzz:"));
    }

    [Fact]
    public void An_unknown_element_type_completes_no_attribute_values()
    {
        var text = Doc("  <Bogus Whatever=\"\" />");

        Assert.Empty(Restored(text, "Whatever=\""));
    }

    // ---- No project --------------------------------------------------------------

    [Fact]
    public void A_null_project_offers_only_directives_in_attribute_name_context()
    {
        var text = Doc("  <TextBlock  />");

        var labels = Labels(Complete(text, "<TextBlock ", null));

        Assert.Equal(
            new[] { "x:Key", "x:Load", "x:Name", "x:Uid", "xmlns:" },
            labels.OrderBy(l => l, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void A_null_project_completes_nothing_outside_attribute_name_context()
    {
        Assert.Empty(Complete(Doc("  <Grid>\n    <\n  </Grid>"), "    <", null));
        Assert.Empty(Complete(Doc("  <TextBlock Visibility=\"\" />"), "Visibility=\"", null));
        Assert.Empty(Complete(Doc("  <Grid>\n    \n  </Grid>"), "<Grid>\n  ", null));
    }

    // ---- Robustness --------------------------------------------------------------------------

    // Closing tags are covered separately below: a half-typed
    // end tag now completes (that is the whole point of the feature). Plain element TEXT is still
    // silent, which is what the second assertion holds onto.
    [Fact]
    public void A_half_typed_end_tag_completes_while_element_text_stays_silent()
    {
        var text = Doc("  <Grid></Gr\n  ");

        Assert.Equal("Grid", Assert.Single(Restored(text, "</Gr")).Label);
        Assert.Empty(Restored(Doc("  <Grid>\n    \n  </Grid>"), "<Grid>\n  "));
    }

    [Fact]
    public void A_caret_past_the_name_of_an_end_tag_completes_nothing()
    {
        var text = Doc("  <Grid></Grid >");

        Assert.Empty(Restored(text, "</Grid "));
    }

    // {StaticResource completes resource keys (see the markup-extension tests below).
    // What's still silent is a NAMED member with no v1 value-completion rule of its own -
    // ConverterParameter isn't Mode, isn't ElementName, and isn't a nested extension.
    [Fact]
    public void A_named_member_with_no_v1_value_rule_is_silent()
    {
        var text = Doc("  <TextBlock Text=\"{Binding Path=Greeting, ConverterParameter=\" />");

        Assert.Empty(Restored(text, "ConverterParameter="));
    }

    // ---- Markup-extension internals -----------------------------------

    // Behavior 1: {StaticResource / {ThemeResource first positional -> workspace resource keys.
    [Fact]
    public void StaticResource_first_positional_completes_workspace_resource_keys()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource \" />");

        var items = Restored(text, "{StaticResource ");
        var labels = Labels(items);

        Assert.Contains("AccentBrush", labels);
        Assert.Contains("TitleSize", labels);
        Assert.All(items, i => Assert.Equal(CompletionItemModelKind.ResourceKey, i.Kind));

        var accent = items.Single(i => i.Label == "AccentBrush");
        Assert.Equal("SolidColorBrush — App.xaml", accent.Detail);
    }

    [Fact]
    public void ThemeResource_first_positional_completes_workspace_resource_keys()
    {
        var text = Doc("  <TextBlock Text=\"{ThemeResource \" />");

        Assert.Contains("TitleSize", Labels(Restored(text, "{ThemeResource ")));
    }

    // A partially typed key is still the "first positional" - the client filters.
    [Fact]
    public void StaticResource_with_a_partial_key_still_offers_the_whole_key_set()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource Acc\" />");

        Assert.Contains("AccentBrush", Labels(Restored(text, "{StaticResource Acc")));
    }

    // Behavior 2: right after '{' -> the static extension-name list.
    [Fact]
    public void A_bare_open_brace_completes_markup_extension_names()
    {
        var text = Doc("  <TextBlock Text=\"{\" />");

        var items = Restored(text, "Text=\"{");

        Assert.Equal(
            new[] { "Binding", "x:Bind", "StaticResource", "ThemeResource", "TemplateBinding", "x:Null", "CustomResource" },
            Labels(items));
        Assert.All(items, i => Assert.Equal(CompletionItemModelKind.MarkupExtension, i.Kind));
    }

    [Fact]
    public void A_partially_typed_extension_name_still_offers_the_whole_name_list()
    {
        var text = Doc("  <TextBlock Text=\"{Bind\" />");

        Assert.Contains("x:Bind", Labels(Restored(text, "Text=\"{Bind")));
    }

    // Behavior 3: member-name completion inside a known extension, and Mode= values.
    [Fact]
    public void Binding_offers_its_member_names()
    {
        var text = Doc("  <TextBlock Text=\"{Binding \" />");

        Assert.Equal(
            new[] { "Path", "Mode", "Converter", "ConverterParameter", "ElementName", "Source", "FallbackValue", "TargetNullValue" },
            Labels(Restored(text, "{Binding ")));
    }

    [Fact]
    public void XBind_offers_its_member_names()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Featured.Label, \" />");

        Assert.Equal(
            new[] { "Mode", "Converter", "ConverterParameter", "FallbackValue", "TargetNullValue", "BindBack" },
            Labels(Restored(text, "Label, ")));
    }

    [Fact]
    public void Mode_equals_completes_binding_modes_for_binding_and_x_bind()
    {
        var bindingText = Doc("  <TextBlock Text=\"{Binding Path=Greeting, Mode=\" />");
        Assert.Equal(new[] { "OneTime", "OneWay", "TwoWay" }, Labels(Restored(bindingText, "Mode=")));

        var xBindText = Doc("  <TextBlock Text=\"{x:Bind Featured.Label, Mode=\" />");
        Assert.Equal(new[] { "OneTime", "OneWay", "TwoWay" }, Labels(Restored(xBindText, "Mode=")));
    }

    // Binding's ElementName= completes x:Name values from THIS document.
    [Fact]
    public void Binding_element_name_completes_x_names_from_the_current_document()
    {
        var text = Doc(
            "  <Grid><TextBlock x:Name=\"Title\" /><TextBlock Text=\"{Binding ElementName=\" /></Grid>");

        Assert.Contains("Title", Labels(Restored(text, "{Binding ElementName=")));
    }

    // Behavior 4: {x:Bind first segment -> the x:Class type's members; after a dot -> the
    // previous segment's resolved member type's members; unresolvable at any hop -> empty.
    [Fact]
    public void XBind_first_segment_completes_the_x_class_types_members()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind \" />");

        var items = Restored(text, "{x:Bind ");
        var labels = Labels(items);

        Assert.Contains("Greeting", labels);
        Assert.Contains("Featured", labels);
        Assert.All(items, i => Assert.Equal(CompletionItemModelKind.BindPath, i.Kind));
    }

    [Fact]
    public void XBind_after_a_dot_resolves_the_previous_segments_member_type()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Featured.\" />");

        var labels = Labels(Restored(text, "{x:Bind Featured."));

        Assert.Contains("Label", labels);
        Assert.Contains("Count", labels);
        Assert.DoesNotContain("Greeting", labels);
    }

    // The client's wordPattern counts '.' as a word character, so at
    // "{x:Bind Featured.|" VS Code's current word is "Featured." - a bare "Label" candidate is
    // filtered out by it, and accepting one would replace the whole word and lose the path.
    // Filter and insert text therefore carry the path so far; only the label stays bare.
    [Fact]
    public void XBind_after_a_dot_filters_and_inserts_the_whole_path_not_just_the_member()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Featured.\" />");

        var label = Assert.Single(Restored(text, "{x:Bind Featured."), i => i.Label == "Label");

        Assert.Equal("Label", label.Label);
        Assert.Equal("Featured.Label", label.FilterText);
        Assert.Equal("Featured.Label", label.InsertText);
    }

    [Fact]
    public void XBind_first_segment_candidates_stay_bare_in_every_field()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind \" />");

        var featured = Assert.Single(Restored(text, "{x:Bind "), i => i.Label == "Featured");

        Assert.Equal("Featured", featured.InsertText);
        Assert.Null(featured.FilterText);
    }

    [Fact]
    public void XBind_partial_member_after_a_dot_still_carries_the_full_path()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Featured.Lab\" />");

        var label = Assert.Single(Restored(text, "{x:Bind Featured.Lab"), i => i.Label == "Label");

        Assert.Equal("Featured.Label", label.FilterText);
        Assert.Equal("Featured.Label", label.InsertText);
    }

    [Fact]
    public void XBind_path_is_silent_when_a_segment_does_not_resolve()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Bogus.\" />");

        Assert.Empty(Restored(text, "{x:Bind Bogus."));
    }

    [Fact]
    public void XBind_path_is_silent_for_a_primitive_typed_segment()
    {
        var text = Doc("  <TextBlock Text=\"{x:Bind Greeting.\" />");

        Assert.Empty(Restored(text, "{x:Bind Greeting."));
    }

    [Fact]
    public void XBind_is_silent_when_the_document_has_no_x_class()
    {
        var text =
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <TextBlock Text=\"{x:Bind \" />\n</Page>";

        Assert.Empty(Restored(text, "{x:Bind "));
    }

    // Behavior 5: xmlns attribute values -> well-known XAML/Uno namespace URIs.
    [Fact]
    public void Xmlns_value_completes_known_namespace_uris()
    {
        var text =
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\" xmlns:extra=\"\">\n" +
            "  <Grid />\n</Page>";

        var items = Restored(text, "xmlns:extra=\"");
        var labels = Labels(items);

        Assert.Contains(Presentation, labels);
        Assert.Contains(XamlNamespace, labels);
        Assert.Contains("http://schemas.openxmlformats.org/markup-compatibility/2006", labels);
        Assert.Contains("http://uno.ui/android", labels);
        Assert.Contains("http://uno.ui/android#using:", labels);
        Assert.Contains("http://uno.ui/ios", labels);
        Assert.Contains("http://uno.ui/ios#using:", labels);
        Assert.Contains("http://uno.ui/wasm", labels);
        Assert.Contains("http://uno.ui/macos", labels);
        Assert.Contains("http://uno.ui/skia", labels);
        Assert.Contains("http://uno.ui/netstdref", labels);
        Assert.Contains("using:Mini.App", labels);
        Assert.All(items, i => Assert.Equal(CompletionItemModelKind.Namespace, i.Kind));
    }

    [Fact]
    public void Xmlns_value_completions_work_without_a_restore()
    {
        var text =
            "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\" xmlns:extra=\"\">\n" +
            "  <Grid />\n</Page>";

        Assert.Contains(
            "using:Mini.App", Labels(Complete(text, "xmlns:extra=\"", LazyDegraded.Value)));
    }

    // ---- Closing-tag completion ---------------------------------------------

    [Fact]
    public void Closing_tag_completes_the_enclosing_unclosed_element()
    {
        var text = Doc("  <Grid><TextBlock /></");

        var item = Assert.Single(Restored(text, "<TextBlock /></"));

        Assert.Equal("Grid", item.Label);
        Assert.Equal("Grid>", item.InsertText);
        Assert.Equal(CompletionItemModelKind.Element, item.Kind);
    }

    [Fact]
    public void Closing_tag_completes_the_INNERMOST_unclosed_element_when_they_nest()
    {
        var text = Doc("  <Grid><StackPanel><TextBlock /></");

        var item = Assert.Single(Restored(text, "<TextBlock /></"));

        Assert.Equal("StackPanel", item.Label);
        Assert.Equal("StackPanel>", item.InsertText);
    }

    [Fact]
    public void Closing_tag_keeps_the_prefix_the_document_spells_the_element_with()
    {
        var text = Doc("  <controls:Badge><TextBlock /></");

        var item = Assert.Single(Restored(text, "<TextBlock /></"));

        Assert.Equal("controls:Badge", item.Label);
        Assert.Equal("controls:Badge>", item.InsertText);
    }

    [Fact]
    public void Closing_tag_completion_needs_no_project_metadata()
    {
        var text = Doc("  <Grid><TextBlock /></");

        var item = Assert.Single(Complete(text, "<TextBlock /></", null));

        Assert.Equal("Grid", item.Label);
    }

    // Partway through typing the name, the caret is still in the closing tag - the same single
    // candidate has to be offered, or the list goes empty as soon as the user types a letter.
    [Fact]
    public void Closing_tag_still_completes_once_part_of_the_name_is_typed()
    {
        var text = Doc("  <Grid><TextBlock /></Gr");

        var item = Assert.Single(Restored(text, "</Gr"));

        Assert.Equal("Grid", item.Label);
        Assert.Equal("Grid>", item.InsertText);
    }

    [Fact]
    public void The_engine_never_throws_on_malformed_input()
    {
        string[] garbage =
        {
            string.Empty, "<", "</", "<<<>>>", "<Page", "<Page ", "<Page a=", "<Page a=\"",
            "<!-- <Page", "<?xml", "<![CDATA[<Page", "<Page>{{{{", "\"\"\"", "<Page x:=\"\" />",
        };

        foreach (var text in garbage)
        {
            for (int offset = -1; offset <= text.Length + 1; offset++)
            {
                var restored = new CompletionEngine(LazyRestored.Value).GetCompletions(XamlDocument.Parse(text), offset);
                var none = new CompletionEngine(null).GetCompletions(XamlDocument.Parse(text), offset);
                Assert.NotNull(restored);
                Assert.NotNull(none);
            }
        }
    }

    // ---- Type-aware sort ordering -------------------------------------------------

    // The client sorts by SortText when one is set and by label otherwise. In attribute-name
    // position the element's OWN members rank first, then inherited ones, then attached
    // properties, then the x: directives, then xmlns: - so on a TextBlock "Text" outranks
    // "Width" outranks "Grid.Row", instead of the three interleaving alphabetically.
    [Fact]
    public void Attribute_name_sort_text_ranks_own_inherited_attached_directive_then_xmlns()
    {
        var text = Doc("  <TextBlock  />");

        var items = Restored(text, "<TextBlock ");
        string? SortOf(string label) => items.Single(i => i.Label == label).SortText;

        Assert.Equal("0_Text", SortOf("Text"));                                 // declared on TextBlock
        Assert.Equal("0_Tapped", SortOf("Tapped"));                             // declared event
        Assert.Equal("1_Width", SortOf("Width"));                               // from FrameworkElement
        Assert.Equal("1_IsHitTestVisible", SortOf("IsHitTestVisible"));         // from UIElement
        Assert.Equal("2_Grid.Row", SortOf("Grid.Row"));                         // catalog attached
        Assert.Equal("2_controls:Badge.Pulse", SortOf("controls:Badge.Pulse")); // source attached
        Assert.Equal("3_x:Name", SortOf("x:Name"));
        Assert.Equal("3_x:Load", SortOf("x:Load"));
        Assert.Equal("4_xmlns:", SortOf("xmlns:"));
    }

    [Fact]
    public void X_class_on_the_root_sorts_with_the_other_directives()
    {
        var text = "<Page xmlns=\"" + Presentation + "\" xmlns:x=\"" + XamlNamespace + "\" >\n  <TextBlock />\n</Page>";

        var xClass = Assert.Single(Restored(text, "\" "), i => i.Label == "x:Class");

        Assert.Equal("3_x:Class", xClass.SortText);
    }

    // No catalog means no base chain to walk, so every member of a source-only type is "own".
    [Fact]
    public void Source_only_type_members_sort_as_own_members_without_a_restore()
    {
        var text = Doc("  <controls:Badge  />");

        var items = Complete(text, "<controls:Badge ", LazyDegraded.Value);

        Assert.Equal("0_Label", items.Single(i => i.Label == "Label").SortText);
        Assert.Equal("3_x:Name", items.Single(i => i.Label == "x:Name").SortText);
    }

    [Fact]
    public void Directives_and_xmlns_sort_last_even_with_no_project()
    {
        var items = Complete(Doc("  <TextBlock  />"), "<TextBlock ", null);

        Assert.Equal("3_x:Name", items.Single(i => i.Label == "x:Name").SortText);
        Assert.Equal("4_xmlns:", items.Single(i => i.Label == "xmlns:").SortText);
    }

    [Fact]
    public void Element_name_sort_text_ranks_types_before_property_elements()
    {
        var text = Doc("  <Grid>\n    <\n  </Grid>");

        var items = Restored(text, "    <");

        Assert.Equal("0_TextBlock", items.Single(i => i.Label == "TextBlock").SortText);
        Assert.Equal("1_Grid.RowDefinitions", items.Single(i => i.Label == "Grid.RowDefinitions").SortText);
    }

    [Fact]
    public void Prefixed_element_sort_text_is_built_from_the_label()
    {
        var text = Doc("  <controls:Badge>\n    <controls:\n  </controls:Badge>");

        var items = Restored(text, "\n    <controls:"); // the inner, half-typed tag - not Badge's own

        Assert.Equal("0_Badge", items.Single(i => i.Label == "Badge").SortText);
        Assert.Equal("1_controls:Badge.Label", items.Single(i => i.Label == "controls:Badge.Label").SortText);
    }

    // WinUI enum order is meaningful (Visibility: Visible, Collapsed; Dock: Left, Top, Right,
    // Bottom), so the sort text pins declaration order instead of the client's alphabetical
    // default - for instance and attached enum-typed members alike.
    [Fact]
    public void Enum_values_sort_in_declaration_order()
    {
        var visibility = Restored(Doc("  <TextBlock Visibility=\"\" />"), "Visibility=\"");
        Assert.Equal(new[] { "00_Visible", "01_Collapsed" }, visibility.Select(i => i.SortText).ToArray());

        var dock = Restored(Doc("  <TextBlock Grid.Dock=\"\" />"), "Grid.Dock=\"");
        Assert.Equal(new[] { "00_Left", "01_Top", "02_Right", "03_Bottom" }, dock.Select(i => i.SortText).ToArray());
    }

    [Fact]
    public void Candidates_outside_the_ranked_contexts_carry_no_sort_text()
    {
        Assert.All(Restored(Doc("  <TextBlock IsHitTestVisible=\"\" />"), "IsHitTestVisible=\""), i => Assert.Null(i.SortText));
        Assert.All(Restored(Doc("  <TextBlock Text=\"{\" />"), "Text=\"{"), i => Assert.Null(i.SortText));
        Assert.All(Restored(Doc("  <Grid>\n    <x:\n  </Grid>"), "    <x:"), i => Assert.Null(i.SortText));
        Assert.Null(Assert.Single(Restored(Doc("  <Grid><TextBlock /></"), "<TextBlock /></")).SortText);
    }

    // ---- Brush / color names ------------------------------------------------------

    // The shared WinUI fixture has no Brush; this one adds the brush hierarchy and a control
    // carrying one property of each shape the rule has to tell apart.
    private const string BrushFixtureSource = """
        namespace Windows.UI { public struct Color { } }
        namespace Microsoft.UI { public struct Color { } }
        namespace Microsoft.UI.Xaml.Media
        {
            public class Brush { }
            public class SolidColorBrush : Brush { }
        }
        namespace Microsoft.UI.Xaml.Controls
        {
            public class Swatch
            {
                public Microsoft.UI.Xaml.Media.Brush Background { get; set; }
                public Microsoft.UI.Xaml.Media.SolidColorBrush Foreground { get; set; }
                public Windows.UI.Color Tint { get; set; }
                public Microsoft.UI.Color Accent { get; set; }
                public string Label { get; set; }
            }
        }
        """;

    private static readonly Lazy<ProjectContext> LazyBrushes = new(() =>
    {
        var context = BuildMiniproject();
        context.Assemblies = TestCatalogs.CatalogFrom(BrushFixtureSource, "Synthetic.Brushes");
        return context;
    });

    private static IReadOnlyList<CompletionItemModel> Brushes(string text, string marker) =>
        Complete(text, marker, LazyBrushes.Value);

    [Fact]
    public void Brush_typed_attribute_completes_the_named_colors()
    {
        var items = Brushes(Doc("  <Swatch Background=\"\" />"), "Background=\"");
        var labels = Labels(items);

        Assert.Equal(141, items.Count);
        Assert.Equal("AliceBlue", labels[0]);
        Assert.Equal("YellowGreen", labels[^1]);
        Assert.Contains("Transparent", labels);
        Assert.Contains("CornflowerBlue", labels);
        Assert.Equal(labels, labels.Distinct(StringComparer.Ordinal).ToArray());
        Assert.All(items, i => Assert.Equal(CompletionItemModelKind.EnumValue, i.Kind));
        Assert.All(items, i => Assert.Equal("Named color", i.Detail));
        Assert.All(items, i => Assert.Equal(i.Label, i.InsertText));
        Assert.All(items, i => Assert.Null(i.SortText)); // the list is already alphabetical
    }

    [Fact]
    public void Brush_derived_typed_attribute_completes_the_named_colors()
    {
        Assert.Contains("Red", Labels(Brushes(Doc("  <Swatch Foreground=\"\" />"), "Foreground=\"")));
    }

    [Fact]
    public void Color_typed_attribute_completes_the_named_colors()
    {
        Assert.Contains("Red", Labels(Brushes(Doc("  <Swatch Tint=\"\" />"), "Tint=\"")));     // Windows.UI.Color
        Assert.Contains("Red", Labels(Brushes(Doc("  <Swatch Accent=\"\" />"), "Accent=\""))); // Microsoft.UI.Color
    }

    [Fact]
    public void String_typed_attribute_does_not_complete_colors()
    {
        Assert.Empty(Brushes(Doc("  <Swatch Label=\"\" />"), "Label=\""));
    }

    [Fact]
    public void Named_colors_are_not_offered_when_the_value_is_a_markup_extension()
    {
        // Inside the extension the resource keys win; past its closing brace nothing does.
        Assert.DoesNotContain(
            "Red", Labels(Brushes(Doc("  <Swatch Background=\"{StaticResource \" />"), "{StaticResource ")));
        Assert.Empty(Brushes(Doc("  <Swatch Background=\"{StaticResource AccentBrush}\" />"), "AccentBrush}"));
    }

    // ---- Unknown xmlns URIs -------------------------------------------------------

    // ProjectContext maps ANY URI naming no CLR namespace onto the WinUI default set - right for
    // the presentation and Uno conditional URIs, wrong for a designer or third-party vocabulary.
    // Diagnostics already skip such subtrees; completion now answers them the same way, with
    // silence, instead of offering the whole control library behind "d:" or "tk:".
    private static string DesignerDoc(string body) =>
        "<Page xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\"\n" +
        "      xmlns:tk=\"http://mycompany.com/controls\">\n" +
        body + "\n</Page>";

    [Fact]
    public void A_prefix_bound_to_an_unknown_uri_completes_no_element_names()
    {
        Assert.Empty(Restored(DesignerDoc("  <Grid>\n    <tk:\n  </Grid>"), "<tk:"));
        Assert.Empty(Restored(DesignerDoc("  <Grid>\n    <d:\n  </Grid>"), "<d:"));

        // The default prefix is untouched by the unknown ones declared next to it.
        Assert.Contains("TextBlock", Labels(Restored(DesignerDoc("  <Grid>\n    <\n  </Grid>"), "    <")));
    }

    [Fact]
    public void An_element_behind_an_unknown_uri_completes_no_attribute_names()
    {
        // "tk:TextBlock" must not borrow WinUI's TextBlock members - and nothing else is offered
        // for it either, matching the analyzer's whole-subtree skip for such a namespace.
        Assert.Empty(Restored(DesignerDoc("  <tk:TextBlock  />"), "<tk:TextBlock "));
        Assert.Empty(Restored(DesignerDoc("  <d:DesignData  />"), "<d:DesignData "));
    }

    [Fact]
    public void An_element_behind_an_unknown_uri_completes_no_attribute_values()
    {
        Assert.Empty(Restored(DesignerDoc("  <tk:TextBlock Visibility=\"\" />"), "Visibility=\""));

        // An unknown-URI attached spelling on a KNOWN element does not resolve through WinUI either.
        Assert.Empty(Restored(DesignerDoc("  <TextBlock tk:Grid.Dock=\"\" />"), "tk:Grid.Dock=\""));
    }

    [Fact]
    public void Attached_properties_are_never_spelled_with_an_unknown_uri_prefix()
    {
        // No default xmlns, so "d" is the only prefix that could (wrongly) be taken to reach Grid.
        var text =
            "<Page xmlns:x=\"" + XamlNamespace + "\"\n" +
            "      xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\">\n" +
            "  <TextBlock  />\n</Page>";

        var labels = Labels(Restored(text, "<TextBlock "));

        Assert.DoesNotContain("d:Grid.Row", labels);
        Assert.DoesNotContain("Grid.Row", labels);
        Assert.Contains("x:Name", labels); // the element itself is not behind an unknown URI
    }

    // The XAML and markup-compatibility URIs are KNOWN, so an x: element
    // keeps its directive completion (x:Key on <x:String> is the resource-dictionary idiom).
    [Fact]
    public void An_element_behind_the_xaml_uri_still_completes_directives()
    {
        Assert.Contains("x:Key", Labels(Restored(Doc("  <x:String  />"), "<x:String ")));
    }

    // ---- ContentProperty-aware child-element ranking -----------------------------

    // The shared WinUI fixture declares no [ContentProperty]. This one carries the attribute
    // (the real WinUI/Uno shape: parameterless ctor + named "Name" argument, which is what
    // AssemblyExtractor reads) on the two parent shapes that matter - Border, whose content
    // property is typed as the element base, and Panel, whose content property is a collection
    // nothing derives from - plus enough leaf types to tell "assignable" from "not" apart.
    // StackPanel declares nothing itself and inherits Panel's via the catalog's base walk; Swatch
    // has property elements but no content property at all.
    private const string ContentPropertyFixtureSource = """
        namespace Microsoft.UI.Xaml.Markup
        {
            public sealed class ContentPropertyAttribute : System.Attribute
            {
                public string Name;
                public ContentPropertyAttribute() { }
            }
        }
        namespace Microsoft.UI.Xaml
        {
            public class DependencyObject { }
            public class UIElement : DependencyObject { }
            public class FrameworkElement : UIElement { public double Width { get; set; } }
        }
        namespace Microsoft.UI.Xaml.Media
        {
            public class Brush { }
            public class SolidColorBrush : Brush { }
        }
        namespace Microsoft.UI.Xaml.Controls
        {
            public class UIElementCollection { }

            [Microsoft.UI.Xaml.Markup.ContentProperty(Name = "Child")]
            public class Border : Microsoft.UI.Xaml.FrameworkElement
            {
                public Microsoft.UI.Xaml.UIElement Child { get; set; }
                public Microsoft.UI.Xaml.Media.Brush Background { get; set; }
            }

            [Microsoft.UI.Xaml.Markup.ContentProperty(Name = "Children")]
            public class Panel : Microsoft.UI.Xaml.FrameworkElement
            {
                public UIElementCollection Children { get; } = new UIElementCollection();
                public Microsoft.UI.Xaml.Media.Brush Background { get; set; }
            }

            public class StackPanel : Panel { }

            public class TextBlock : Microsoft.UI.Xaml.FrameworkElement { public string Text { get; set; } = ""; }

            public class Swatch : Microsoft.UI.Xaml.FrameworkElement
            {
                public Microsoft.UI.Xaml.Media.Brush Fill { get; set; }
                public Microsoft.UI.Xaml.UIElement Overlay { get; set; }
            }
        }
        """;

    private static readonly Lazy<ProjectContext> LazyContentProperties = new(() =>
    {
        var context = BuildMiniproject();
        context.Assemblies = TestCatalogs.CatalogFrom(ContentPropertyFixtureSource, "Synthetic.ContentProperties");
        return context;
    });

    private static IReadOnlyList<CompletionItemModel> ContentProperties(string text, string marker) =>
        Complete(text, marker, LazyContentProperties.Value);

    private static string? SortTextOf(IEnumerable<CompletionItemModel> items, string label) =>
        items.Single(i => i.Label == label).SortText;

    // Border.Child is a UIElement: the types a user can actually put there rank ahead of the ones
    // they can't, and NOTHING is dropped - the brush is still offered, just later.
    [Fact]
    public void Under_a_border_uielement_assignable_types_rank_ahead_of_the_rest()
    {
        var items = ContentProperties(Doc("  <Border>\n    <\n  </Border>"), "    <");

        Assert.Equal("0_TextBlock", SortTextOf(items, "TextBlock"));
        Assert.Equal("0_Panel", SortTextOf(items, "Panel"));
        Assert.Equal("0_StackPanel", SortTextOf(items, "StackPanel"));
        Assert.Equal("0_Border", SortTextOf(items, "Border"));
        Assert.Equal("0_UIElement", SortTextOf(items, "UIElement"));               // the content type itself
        Assert.Equal("0z_SolidColorBrush", SortTextOf(items, "SolidColorBrush"));
        Assert.Equal("0z_Brush", SortTextOf(items, "Brush"));
        Assert.Equal("0z_UIElementCollection", SortTextOf(items, "UIElementCollection"));
    }

    [Fact]
    public void Content_property_ranking_never_filters_a_candidate()
    {
        // Same catalog, same typed prefix: the element-kind label set under a content-property
        // parent must be exactly the set under a parent without one.
        static string[] ElementLabels(IEnumerable<CompletionItemModel> items) =>
            items.Where(i => i.Kind == CompletionItemModelKind.Element).Select(i => i.Label).OrderBy(l => l, StringComparer.Ordinal).ToArray();

        var underBorder = ElementLabels(ContentProperties(Doc("  <Border>\n    <\n  </Border>"), "    <"));
        var underSwatch = ElementLabels(ContentProperties(Doc("  <Swatch>\n    <\n  </Swatch>"), "    <"));

        Assert.NotEmpty(underBorder);
        Assert.Equal(underSwatch, underBorder);
        Assert.Contains("SolidColorBrush", underBorder);
    }

    [Fact]
    public void The_content_property_element_sorts_first_among_property_elements()
    {
        var items = ContentProperties(Doc("  <Border>\n    <\n  </Border>"), "    <");

        var child = Assert.Single(items, i => i.Label == "Border.Child");
        Assert.Equal("1_0_Border.Child", child.SortText);
        Assert.Equal(CompletionItemModelKind.Property, child.Kind);
        Assert.Equal("Border.Child", child.InsertText);
        Assert.Equal("Microsoft.UI.Xaml.UIElement (content property)", child.Detail);

        var background = Assert.Single(items, i => i.Label == "Border.Background");
        Assert.Equal("1_Border.Background", background.SortText);
        Assert.Equal("Microsoft.UI.Xaml.Media.Brush", background.Detail); // the others are untouched
    }

    // Panel.Children is a UIElementCollection, and no candidate derives from a collection - the
    // type says nothing useful about which children to put first, so the concrete-type ranking
    // stays flat (NOT "everything demoted", and not "the collection type itself promoted" either).
    // The property element still knows it is the content property.
    [Fact]
    public void A_collection_typed_content_property_leaves_the_type_ranking_flat()
    {
        var items = ContentProperties(Doc("  <Panel>\n    <\n  </Panel>"), "    <");

        var elements = items.Where(i => i.Kind == CompletionItemModelKind.Element).ToList();
        Assert.NotEmpty(elements);
        Assert.All(elements, i => Assert.Equal("0_" + i.Label, i.SortText));
        Assert.Equal("0_UIElementCollection", SortTextOf(items, "UIElementCollection"));
        Assert.Equal("0_SolidColorBrush", SortTextOf(items, "SolidColorBrush"));

        Assert.Equal("1_0_Panel.Children", SortTextOf(items, "Panel.Children"));
        Assert.Equal("1_Panel.Background", SortTextOf(items, "Panel.Background"));
    }

    // [ContentProperty] is read through the catalog's base walk, so a type that declares none of
    // its own still ranks its inherited content property first.
    [Fact]
    public void An_inherited_content_property_ranks_the_derived_types_property_element_first()
    {
        var items = ContentProperties(Doc("  <StackPanel>\n    <\n  </StackPanel>"), "    <");

        Assert.Equal("1_0_StackPanel.Children", SortTextOf(items, "StackPanel.Children"));
        Assert.Equal("1_StackPanel.Background", SortTextOf(items, "StackPanel.Background"));
        Assert.All(items.Where(i => i.Kind == CompletionItemModelKind.Element), i => Assert.Equal("0_" + i.Label, i.SortText));
    }

    // No content property on the parent -> exactly the usual shape: every type "0_", every
    // property element "1_", nothing promoted, nothing demoted, no detail suffix.
    [Fact]
    public void A_parent_without_a_content_property_keeps_the_flat_ranking()
    {
        var items = ContentProperties(Doc("  <Swatch>\n    <\n  </Swatch>"), "    <");

        Assert.All(items.Where(i => i.Kind == CompletionItemModelKind.Element), i => Assert.Equal("0_" + i.Label, i.SortText));
        Assert.All(items.Where(i => i.Kind == CompletionItemModelKind.Property), i => Assert.Equal("1_" + i.Label, i.SortText));
        Assert.Equal("1_Swatch.Overlay", SortTextOf(items, "Swatch.Overlay")); // UIElement-typed, but not the content property
        Assert.DoesNotContain(items, i => i.Detail is { } d && d.Contains("(content property)", StringComparison.Ordinal));
    }

    // An Uno conditional prefix resolves to the same default set; the ranking follows the parent,
    // not the typed prefix, and the sort text is still built from the bare label.
    [Fact]
    public void Content_property_ranking_applies_to_a_prefixed_candidate_set_too()
    {
        var items = ContentProperties(Doc("  <Border>\n    <android:\n  </Border>"), "<android:");

        Assert.Equal("0_TextBlock", SortTextOf(items, "TextBlock"));
        Assert.Equal("0z_SolidColorBrush", SortTextOf(items, "SolidColorBrush"));
        Assert.DoesNotContain(items, i => i.Kind == CompletionItemModelKind.Property); // a different namespace than the parent's
    }

    // The shared WinUI catalog declares no [ContentProperty] anywhere, so the usual ordering
    // tests above are the byte-for-byte regression guard; this pins the same thing for a parent
    // the engine cannot resolve at all.
    [Fact]
    public void An_unresolved_parent_keeps_the_flat_ranking()
    {
        var items = ContentProperties(Doc("  <Bogus>\n    <\n  </Bogus>"), "    <");

        Assert.NotEmpty(items);
        Assert.All(items, i => Assert.Equal(CompletionItemModelKind.Element, i.Kind));
        Assert.All(items, i => Assert.Equal("0_" + i.Label, i.SortText));
    }

    // ---- Consumer call sites switched onto ProjectContext's multi-project views ----
    //
    // Exercised against the App+Lib fixture (MultiprojectFixture): App.csproj carries a
    // <ProjectReference> to Lib.csproj, App/MainPage.xaml uses lib:Gauge / lib:Gauge.Pulse /
    // {StaticResource LibBrush} verbatim (see AppMainPageDoc). Built through the real
    // WorkspaceIndexer (not the synthetic ProjectContext the miniproject tests above use) because
    // ReferencedProjects is only ever populated by WorkspaceIndexer.LinkProjectReferences - a
    // hand-built ProjectContext has an empty closure and would silently fall back to own-project-
    // only behavior, proving nothing about the widening under test.

    private static string AppMainPageDoc(string body) =>
        "<Page x:Class=\"Multi.App.MainPage\"\n" +
        "      xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:lib=\"using:Multi.Lib.Controls\">\n" +
        body + "\n</Page>";

    // Site #1 (CompletionEngine.cs SourceAttachedProperties): project.Sources.All() -> AllVisibleSourceTypes().
    [Fact]
    public async Task Element_names_under_a_referenced_projects_prefix_come_from_its_source_index()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text = AppMainPageDoc("  <Grid>\n    <lib:\n  </Grid>");

        var labels = Labels(Complete(text, "<lib:", appProject));

        Assert.Contains("Gauge", labels);
    }

    [Fact]
    public async Task Source_declared_attached_properties_from_a_referenced_project_are_offered_with_their_binding_prefix()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text = AppMainPageDoc("  <TextBlock  />");

        var items = Complete(text, "<TextBlock ", appProject);
        var item = Assert.Single(items, i => i.Label == "lib:Gauge.Pulse");

        Assert.Equal(CompletionItemModelKind.AttachedProperty, item.Kind);
        Assert.Equal("lib:Gauge.Pulse", item.InsertText);
    }

    // Site #2 (MarkupExtensions.cs ResourceKeyCandidates): _project.Xaml.Resources -> VisibleXaml.
    [Fact]
    public async Task StaticResource_completion_includes_a_referenced_projects_resource_key()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text = AppMainPageDoc("  <TextBlock Text=\"{StaticResource \" />");

        Assert.Contains("LibBrush", Labels(Complete(text, "{StaticResource ", appProject)));
    }

    // Site #3 (MarkupExtensions.cs BindPathCandidates): the x:Class root-type lookup now searches
    // VisibleSources - here the x:Class itself names a type that lives only in the referenced
    // project, which only resolves at all because of the widening.
    [Fact]
    public async Task XBind_root_type_lookup_resolves_an_x_class_declared_in_a_referenced_project()
    {
        var appProject = await MultiprojectFixture.AppContextAsync();
        var text =
            "<Page x:Class=\"Multi.Lib.Controls.Gauge\"\n" +
            "      xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + XamlNamespace + "\">\n" +
            "  <TextBlock Text=\"{x:Bind \" />\n</Page>";

        var labels = Labels(Complete(text, "{x:Bind ", appProject));

        Assert.Contains("Level", labels);
    }

    // Direction guard: the reference edge is one-way. A
    // referenced project's OWN context must never see the referencing project's types, even
    // though the referencing project sees the referenced project's. Kept to this one place:
    // the individual widened call sites above don't each need their own
    // copy of this same direction check.
    [Fact]
    public async Task A_referenced_projects_own_context_does_not_see_the_referencing_projects_types()
    {
        var libProject = await MultiprojectFixture.LibContextAsync();
        var text =
            "<Page xmlns=\"" + Presentation + "\"\n" +
            "      xmlns:x=\"" + XamlNamespace + "\"\n" +
            "      xmlns:app=\"using:Multi.App.Controls\">\n" +
            "  <Grid>\n    <app:\n  </Grid>\n</Page>";

        Assert.DoesNotContain("SuperGauge", Labels(Complete(text, "<app:", libProject)));
    }

    // ---- The RootNamespace-prefixed hops in ResolveBindType --------------
    //
    // ResolveBindType's three steps are: the type text as written, then RootNamespace-prefixed
    // (own project's first, then each referenced project's own RootNamespace against its own
    // sources), then the assembly catalog. Steps 2 and 3 had zero coverage - every fixture above
    // spells member types out in full, so step 1 always answered - even though the short spelling
    // they exist for ("public Widget? Item { get; set; }", with a using) is what real code writes.
    // See RootNamespaceHopFixture.

    [Fact]
    public async Task XBind_path_resolves_a_member_typed_with_its_own_projects_bare_type_name()
    {
        using var fixture = await RootNamespaceHopFixture.CreateAsync();
        var text = RootNamespaceHopFixture.AppDoc("  <TextBlock Text=\"{x:Bind Own.\" />");

        // "Gadget" only resolves as project.RootNamespace + ".Gadget" = "HopApp.Gadget".
        Assert.Contains("Tag", Labels(Complete(text, "{x:Bind Own.", fixture.App)));
    }

    [Fact]
    public async Task XBind_path_resolves_a_member_typed_with_a_referenced_projects_bare_type_name()
    {
        using var fixture = await RootNamespaceHopFixture.CreateAsync();
        var text = RootNamespaceHopFixture.AppDoc("  <TextBlock Text=\"{x:Bind Item.\" />");

        // "Widget" resolves only through the REFERENCED project's own RootNamespace:
        // "HopLib.Widget". The App's own RootNamespace ("HopApp.Widget") does not exist.
        Assert.Contains("Caption", Labels(Complete(text, "{x:Bind Item.", fixture.App)));
    }
}
