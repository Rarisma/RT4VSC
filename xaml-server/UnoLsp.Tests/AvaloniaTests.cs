using UnoLsp.Features.Completion;
using UnoLsp.Features.Diagnostics;
using UnoLsp.Features.Hover;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Tests;

/// <summary>
/// Avalonia support end to end, against a synthetic Avalonia-shaped assembly compiled the same way
/// <see cref="TestCatalogs.WinUi"/> is: [XmlnsDefinition] mapping onto https://github.com/avaloniaui,
/// [Content] on properties, AttachedProperty&lt;T&gt; fields, markup extensions with generic bases.
/// </summary>
public class AvaloniaTests
{
    private const string AvaloniaUri = "https://github.com/avaloniaui";
    private const string XamlUri = "http://schemas.microsoft.com/winfx/2006/xaml";

    public const string AvaloniaFixtureSource = """
        [assembly: Avalonia.Metadata.XmlnsDefinition("https://github.com/avaloniaui", "Avalonia")]
        [assembly: Avalonia.Metadata.XmlnsDefinition("https://github.com/avaloniaui", "Avalonia.Controls")]
        [assembly: Avalonia.Metadata.XmlnsDefinition("https://github.com/avaloniaui", "Avalonia.Layout")]
        [assembly: Avalonia.Metadata.XmlnsDefinition("https://github.com/avaloniaui", "Avalonia.Media")]
        [assembly: Avalonia.Metadata.XmlnsDefinition("https://github.com/avaloniaui", "Avalonia.Markup.Xaml.MarkupExtensions")]
        namespace Avalonia.Metadata
        {
            [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)]
            public sealed class XmlnsDefinitionAttribute : System.Attribute
            {
                public XmlnsDefinitionAttribute(string xmlNamespace, string clrNamespace) { }
            }
            [System.AttributeUsage(System.AttributeTargets.Property)]
            public sealed class ContentAttribute : System.Attribute { }
        }
        namespace Avalonia
        {
            public class AvaloniaProperty { }
            public class StyledProperty<T> : AvaloniaProperty { }
            public class AttachedProperty<T> : AvaloniaProperty { }
            public class AvaloniaObject { }
            public class StyledElement : AvaloniaObject
            {
                public string Name { get; set; }
                public Avalonia.Controls.Classes Classes { get; set; }
            }
            public class Visual : StyledElement { public bool IsVisible { get; set; } }
        }
        namespace Avalonia.Layout
        {
            public enum HorizontalAlignment { Stretch, Left, Center, Right }
            public class Layoutable : Avalonia.Visual
            {
                public HorizontalAlignment HorizontalAlignment { get; set; }
                public double Width { get; set; }
            }
        }
        namespace Avalonia.Media
        {
            public interface IBrush { }
            public class Brush : IBrush { }
            public class SolidColorBrush : Brush { }
            public struct Color { }
        }
        namespace Avalonia.Controls
        {
            public class Classes { }
            public class Control : Avalonia.Layout.Layoutable { public event System.EventHandler Tapped; }
            public class TemplatedControl : Control { public Avalonia.Media.IBrush Background { get; set; } }
            public class ContentControl : TemplatedControl { [Avalonia.Metadata.Content] public object Content { get; set; } }
            public class UserControl : ContentControl { }
            public class Window : ContentControl { public string Title { get; set; } }
            public class Button : ContentControl { public event System.EventHandler Click; }
            public class Controls { }
            public class Panel : Control { [Avalonia.Metadata.Content] public Controls Children { get; } }
            public class StackPanel : Panel { }
            public class Grid : Panel
            {
                public string ColumnDefinitions { get; set; }
                public static readonly Avalonia.AttachedProperty<int> RowProperty = null;
                public static int GetRow(Control c) => 0;
                public static void SetRow(Control c, int v) { }
            }
            public enum Dock { Left, Bottom, Right, Top }
            public class DockPanel : Panel
            {
                // No Get/Set accessors: the value type comes from the field's generic argument.
                public static readonly Avalonia.AttachedProperty<Dock> DockProperty = null;
            }
            public class TextBlock : Control
            {
                public string Text { get; set; }
                public Avalonia.Media.IBrush Foreground { get; set; }
            }
            // An attached property re-exposed with an instance wrapper of the same name.
            public class TextElement : Avalonia.StyledElement
            {
                public double FontSize { get; set; }
                public static readonly Avalonia.AttachedProperty<double> FontSizeProperty = null;
                public static double GetFontSize(Control c) => 0;
                public static void SetFontSize(Control c, double v) { }
            }
        }
        namespace Avalonia.Markup.Xaml.MarkupExtensions
        {
            public abstract class OnExtensionBase<TReturn, TOn>
            {
                public TReturn Default { get; set; }
            }
            public class On
            {
                public string Options { get; set; }
                [Avalonia.Metadata.Content] public object Content { get; set; }
            }
            public class OnPlatformExtension : OnExtensionBase<object, On>
            {
                public object Windows { get; set; }
            }
        }
        """;

    private static readonly Lazy<MetadataCatalog> LazyCatalog = new(() =>
    {
        var dll = TestCatalogs.CompileToDll(AvaloniaFixtureSource, "AvaloniaFixture");
        var xmlns = new List<XmlnsDefinition>();
        var types = AssemblyExtractor.Extract(dll, xmlns).ToList();
        return MetadataCatalog.FromTypes(types, xmlns);
    });

    private static MetadataCatalog Catalog => LazyCatalog.Value;

    private const string ViewModelSource = """
        namespace Mini.App.ViewModels;
        public class MainViewModel
        {
            public string Title { get; set; } = "";
            public Person Owner { get; set; } = new();
            public bool IsCompact { get; set; }
        }
        public class Person { public string Email { get; set; } = ""; }
        """;

    private const string RatingSource = """
        using Avalonia;
        using Avalonia.Controls;
        namespace Mini.App.Controls;
        public class Rating : TemplatedControl
        {
            public static readonly StyledProperty<int> StarsProperty = AvaloniaProperty.Register<Rating, int>(nameof(Stars));
            public int Stars { get => GetValue(StarsProperty); set => SetValue(StarsProperty, value); }
            public static readonly AttachedProperty<bool> GlowProperty = AvaloniaProperty.RegisterAttached<Rating, Control, bool>("Glow");
            public string Computed { get { return ""; } }
            public event System.EventHandler? Rated;
        }
        """;

    private static readonly Lazy<ProjectContext> LazyProject = new(() =>
        TestCatalogs.ProjectFrom(Catalog, ("ViewModels.cs", ViewModelSource), ("Rating.cs", RatingSource)));

    private static ProjectContext Project => LazyProject.Value;

    private static string Doc(string body, string rootAttributes = "") =>
        "<Window xmlns=\"" + AvaloniaUri + "\"\n" +
        "        xmlns:x=\"" + XamlUri + "\"\n" +
        "        xmlns:vm=\"using:Mini.App.ViewModels\"\n" +
        "        xmlns:controls=\"using:Mini.App.Controls\"\n" +
        "        x:Class=\"Mini.App.MainWindow\"\n" +
        "        x:DataType=\"vm:MainViewModel\"" + rootAttributes + ">\n" +
        body + "\n</Window>";

    private static IReadOnlyList<XamlDiagnostic> Analyze(string text) =>
        MetadataAnalyzer.Analyze(XamlDocument.Parse(text), Project);

    private static IReadOnlyList<CompletionItemModel> Complete(string text, string marker) =>
        new CompletionEngine(Project).GetCompletions(
            XamlDocument.Parse(text), text.IndexOf(marker, StringComparison.Ordinal) + marker.Length);

    private static string[] Labels(IEnumerable<CompletionItemModel> items) => items.Select(i => i.Label).ToArray();

    // ---- dialect --------------------------------------------------------------------------------

    [Fact]
    public void Dialect_is_read_from_the_root_xmlns()
    {
        Assert.Equal(XamlDialect.Avalonia, XamlDialects.Of(XamlDocument.Parse(Doc(""))));
        Assert.Equal(XamlDialect.WinUI, XamlDialects.Of(XamlDocument.Parse(
            "<Page xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" />")));
    }

    [Fact]
    public void The_avalonia_uri_is_a_known_xaml_namespace()
    {
        Assert.True(UnoNamespaces.IsKnownXamlNamespaceUri(AvaloniaUri));
        Assert.True(UnoNamespaces.IsDefaultUiNamespace(AvaloniaUri));
    }

    // ---- metadata -------------------------------------------------------------------------------

    [Fact]
    public void XmlnsDefinitions_are_extracted()
    {
        var namespaces = Catalog.ClrNamespacesForXmlns(AvaloniaUri);
        Assert.Contains("Avalonia.Controls", namespaces);
        Assert.Contains("Avalonia.Markup.Xaml.MarkupExtensions", namespaces);
    }

    [Fact]
    public void The_default_namespace_resolves_through_xmlns_definitions()
    {
        var names = Project.ResolveXmlNamespace(AvaloniaUri).Select(t => t.Name).ToHashSet();
        Assert.Contains("Window", names);
        Assert.Contains("StackPanel", names);
        Assert.Contains("HorizontalAlignment", names); // Avalonia.Layout
        Assert.DoesNotContain("XmlnsDefinitionAttribute", names); // Avalonia.Metadata is not mapped
    }

    [Fact]
    public void The_avalonia_uri_never_borrows_the_winui_set()
    {
        var winUiProject = TestCatalogs.ProjectFrom(TestCatalogs.WinUi);
        Assert.Empty(winUiProject.ResolveXmlNamespace(AvaloniaUri));
    }

    [Fact]
    public void Content_attribute_on_a_property_is_the_content_property()
    {
        Assert.Equal("Children", Catalog.ContentPropertyOf(Catalog.GetType("Avalonia.Controls.StackPanel")!));
        Assert.Equal("Content", Catalog.ContentPropertyOf(Catalog.GetType("Avalonia.Controls.Window")!));
    }

    [Fact]
    public void Attached_property_type_comes_from_the_generic_field_when_there_are_no_accessors()
    {
        var dock = Catalog.GetType("Avalonia.Controls.DockPanel")!.Members.Single(m => m.Name == "Dock");
        Assert.True(dock.IsAttached);
        Assert.Equal("Avalonia.Controls.Dock", dock.TypeFullName);
    }

    [Fact]
    public void Markup_extensions_resolve_without_their_suffix_and_inherit_through_generic_bases()
    {
        var onPlatform = Catalog.GetType("Avalonia.Markup.Xaml.MarkupExtensions.OnPlatform");
        Assert.NotNull(onPlatform);
        var members = Catalog.AllMembers(onPlatform!).Select(m => m.Name).ToHashSet();
        Assert.Contains("Windows", members);
        Assert.Contains("Default", members); // declared on OnExtensionBase<TReturn, TOn>
    }

    [Fact]
    public void Source_scan_understands_avalonia_property_registrations()
    {
        var rating = Project.Sources.GetType("Mini.App.Controls.Rating")!;
        Assert.Contains(rating.Members, m => m.Name == "Stars" && m.TypeText == "int");
        Assert.DoesNotContain(rating.Members, m => m.Name == "Computed");
        Assert.Contains(rating.AttachedDps, m => m.Name == "Glow" && m.TypeText == "bool");
        Assert.Contains(rating.Events, m => m.Name == "Rated");
    }

    [Fact]
    public void A_source_control_deriving_from_an_avalonia_base_is_a_control()
    {
        var types = Project.ResolveXmlNamespace("using:Mini.App.Controls").Select(t => t.Name);
        Assert.Contains("Rating", types);
    }

    [Fact]
    public void An_instance_property_with_a_static_accessor_pair_is_also_attached()
    {
        var fontSize = Catalog.GetType("Avalonia.Controls.TextElement")!.Members.Single(m => m.Name == "FontSize");
        Assert.False(fontSize.IsAttached);
        Assert.True(fontSize.IsAlsoAttached);
        Assert.Contains(Catalog.AttachedProperties(), p => p.Owner.Name == "TextElement" && p.Member.Name == "FontSize");
    }

    [Fact]
    public void The_literal_brace_escape_inside_a_member_value_is_one_literal()
    {
        const string value = "{Binding Ratio, StringFormat={}{0:0.##}%, Mode=OneWay}";
        var node = MarkupExtensionParser.Parse(value, 0)!;
        Assert.Empty(node.Errors);
        Assert.Equal(new[] { "Ratio", "{}{0:0.##}%", "OneWay" }, node.Members.Select(m => m.StringValue).ToArray());
    }

    // ---- diagnostics ----------------------------------------------------------------------------

    [Fact]
    public void A_non_control_project_class_is_not_an_unknown_element()
    {
        var project = TestCatalogs.ProjectFrom(Catalog,
            ("Rating.cs", RatingSource),
            ("Locator.cs", "namespace Mini.App.Controls; public class ViewLocator : Avalonia.Controls.Templates.IDataTemplate { }"));
        var text = Doc("  <Window.DataTemplates><controls:ViewLocator /></Window.DataTemplates>\n  <controls:Rating />");
        Assert.Empty(MetadataAnalyzer.Analyze(XamlDocument.Parse(text), project));
    }

    [Fact]
    public void Idiomatic_avalonia_markup_has_no_diagnostics()
    {
        var text = Doc("""
              <StackPanel Classes="card" Classes.compact="{Binding IsCompact}" HorizontalAlignment="Center">
                <TextBlock Text="{CompiledBinding Title}" TextElement.FontSize="12" Grid.Row="1"
                           DockPanel.Dock="Left" Foreground="Red" Name="Caption" />
                <OnPlatform Default="x"><On Options="macOS" /></OnPlatform>
                <Button Click="OnClick" Background="{DynamicResource AccentBrush}" />
                <controls:Rating Stars="3" controls:Rating.Glow="True" Rated="OnRated" />
              </StackPanel>
            """, " x:CompileBindings=\"True\" Title=\"Hi\"");

        Assert.Empty(Analyze(text));
    }

    [Fact]
    public void Real_mistakes_are_still_reported()
    {
        var text = Doc("""
              <StackPanel HorizontalAlignment="Middle">
                <Buton />
                <Button Nope="1" DockPanel.Dock="Up" />
              </StackPanel>
            """);

        var codes = Analyze(text).Select(d => d.Code).OrderBy(c => c).ToArray();
        Assert.Equal(new[] { "UNO0101", "UNO0102", "UNO0103", "UNO0103" }, codes);
    }

    // ---- completion -----------------------------------------------------------------------------

    [Fact]
    public void Element_completion_offers_avalonia_controls()
    {
        var text = Doc("  <StackPanel><  </StackPanel>");
        var labels = Labels(Complete(text, "<StackPanel><"));
        Assert.Contains("Button", labels);
        Assert.Contains("OnPlatform", labels);
        Assert.DoesNotContain("OnExtensionBase`2", labels);
    }

    [Fact]
    public void Extension_names_are_avalonias()
    {
        var text = Doc("  <TextBlock Text=\"{\" />");
        var labels = Labels(Complete(text, "Text=\"{"));
        Assert.Contains("CompiledBinding", labels);
        Assert.Contains("DynamicResource", labels);
        Assert.Contains("x:Static", labels);
        Assert.DoesNotContain("x:Bind", labels);
        Assert.DoesNotContain("ThemeResource", labels);
    }

    [Fact]
    public void Binding_paths_resolve_against_x_DataType()
    {
        var first = Doc("  <TextBlock Text=\"{Binding \" />");
        var firstLabels = Labels(Complete(first, "{Binding "));
        Assert.Contains("Title", firstLabels);
        Assert.Contains("Owner", firstLabels);
        Assert.Contains("Mode", firstLabels); // a member name is also valid here

        var nested = Doc("  <TextBlock Text=\"{CompiledBinding Owner.}\" />");
        Assert.Equal(new[] { "Email" }, Labels(Complete(nested, "Owner.")));
    }

    [Fact]
    public void Binding_mode_values_are_avalonias()
    {
        var text = Doc("  <TextBlock Text=\"{Binding Title, Mode=}\" />");
        Assert.Contains("OneWayToSource", Labels(Complete(text, "Mode=")));
    }

    [Fact]
    public void Directive_completion_offers_DataType_and_CompileBindings()
    {
        var text = Doc("  <TextBlock  />");
        var labels = Labels(Complete(text, "<TextBlock "));
        Assert.Contains("x:DataType", labels);
        Assert.Contains("x:CompileBindings", labels);
        Assert.DoesNotContain("x:Uid", labels);
        Assert.Contains("Grid.Row", labels);
    }

    [Fact]
    public void Brush_properties_complete_named_colors()
    {
        var text = Doc("  <TextBlock Foreground=\"\" />");
        Assert.Contains("CornflowerBlue", Labels(Complete(text, "Foreground=\"")));
    }

    [Fact]
    public void Xmlns_values_offer_the_avalonia_uri()
    {
        var text = Doc("  <TextBlock xmlns:a=\"\" />");
        var labels = Labels(Complete(text, "xmlns:a=\""));
        Assert.Contains(AvaloniaUri, labels);
        Assert.DoesNotContain("http://uno.ui/android", labels);
    }

    [Fact]
    public void Hover_describes_avalonia_extensions()
    {
        var text = Doc("  <Button Background=\"{DynamicResource AccentBrush}\" />");
        var doc = XamlDocument.Parse(text);
        var hover = HoverBuilder.Build(doc, text.IndexOf("DynamicResource", StringComparison.Ordinal) + 2, Project);
        Assert.NotNull(hover);
    }
}
