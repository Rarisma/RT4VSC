using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using UnoLsp.Features.Hover;
using UnoLsp.Metadata;
using UnoLsp.Parsing;
using UnoLsp.Tests.Metadata;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The pure half of <c>textDocument/hover</c>: <see cref="HoverBuilder"/> takes a document, an
/// offset and (optionally) a project context and returns the Markdown to show plus the span to
/// highlight. The LSP handler over it is a thin adapter.
/// </summary>
public class HoverBuilderTests
{
    private const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Lazy<ProjectContext> LazyRestored = new(() =>
    {
        var context = new ProjectContext
        {
            CsprojPath = Path.Combine(MiniprojectFixture.FixtureRoot, "Mini.csproj"),
            RootNamespace = "Mini.App",
            Sources = SourceIndex.Scan(MiniprojectFixture.FixtureFiles("*.cs")),
            Xaml = XamlIndex.Scan(MiniprojectFixture.FixtureFiles("*.xaml")),
        };
        context.Assemblies = TestCatalogs.WinUi;
        return context;
    });

    // The shared TestCatalogs.WinUi surface carries no doc comments, so the summary half of a
    // hover is exercised against a catalog compiled HERE with an XML doc file emitted beside the
    // dll - the same sibling-<assembly>.xml layout AssemblyExtractor reads for a real package.
    // `Width` is deliberately undocumented, so the "signature only, no prose" shape is covered too.
    private const string DocumentedFixtureSource = """
        namespace Fixture.Docs;
        /// <summary>A panel that docks its content to one edge of its parent.</summary>
        public class DockPanelLite
        {
            /// <summary>The edge to dock against, as a string.</summary>
            public string Edge { get; set; } = "";
            public double Width { get; set; }
        }
        """;

    private static readonly Lazy<ProjectContext> LazyDocumented = new(() =>
    {
        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var compilation = CSharpCompilation.Create(
            "Fixture.Docs",
            new[] { CSharpSyntaxTree.ParseText(DocumentedFixtureSource) },
            new[]
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(Path.Combine(runtimeDirectory, "System.Runtime.dll")),
            },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var dllPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dll");
        var emitResult = compilation.Emit(dllPath, pdbPath: null, xmlDocPath: Path.ChangeExtension(dllPath, ".xml"));
        Assert.True(
            emitResult.Success,
            "Documented fixture compilation failed: " +
            string.Join("; ", emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        return new ProjectContext
        {
            CsprojPath = Path.Combine(Path.GetTempPath(), "Fixture.Docs.csproj"),
            RootNamespace = "Fixture.Docs",
            Sources = SourceIndex.Scan(Array.Empty<string>()),
            Xaml = XamlIndex.Scan(Array.Empty<string>()),
            Assemblies = MetadataCatalog.FromTypes(AssemblyExtractor.Extract(dllPath)),
        };
    });

    private static string DocumentedDoc(string body) =>
        "<Page xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:docs=\"using:Fixture.Docs\">\n" +
        body + "\n</Page>";

    private static string Doc(string body) =>
        "<Page xmlns=\"" + Presentation + "\"\n" +
        "      xmlns:x=\"" + XamlNamespace + "\"\n" +
        "      xmlns:controls=\"using:Mini.App.Controls\">\n" +
        body + "\n</Page>";

    private static int At(string text, string marker) =>
        text.IndexOf(marker, StringComparison.Ordinal) + marker.Length;

    private static HoverResult? Hover(string text, string marker, ProjectContext? project = null) =>
        HoverBuilder.Build(XamlDocument.Parse(text), At(text, marker), project ?? LazyRestored.Value);

    // ---- Element names ------------------------------------------------------------------------

    [Fact]
    public void Hovering_an_element_name_reports_the_types_full_name()
    {
        var text = Doc("  <Grid><TextBlock Text=\"hi\" /></Grid>");

        var hover = Hover(text, "<TextBlo");

        Assert.NotNull(hover);
        Assert.Contains("Microsoft.UI.Xaml.Controls.TextBlock", hover!.Markdown, StringComparison.Ordinal);
        Assert.Equal("TextBlock", text.Substring(hover.Span.Start, hover.Span.Length));
    }

    [Fact]
    public void Hovering_a_prefixed_element_name_includes_the_prefix_in_the_highlighted_span()
    {
        var text = Doc("  <controls:Badge Label=\"new\" />");

        var hover = Hover(text, "<controls:Bad");

        Assert.NotNull(hover);
        Assert.Contains("Mini.App.Controls.Badge", hover!.Markdown, StringComparison.Ordinal);
        Assert.Equal("controls:Badge", text.Substring(hover.Span.Start, hover.Span.Length));
    }

    [Fact]
    public void Hovering_an_unknown_element_name_reports_nothing()
    {
        Assert.Null(Hover(Doc("  <TextBloc />"), "<TextBlo"));
    }

    // ---- Attribute names ----------------------------------------------------------------------

    [Fact]
    public void Hovering_an_attribute_name_reports_the_member_type()
    {
        var text = Doc("  <TextBlock Text=\"hi\" />");

        var hover = Hover(text, "<TextBlock Tex");

        Assert.NotNull(hover);
        Assert.Contains("System.String", hover!.Markdown, StringComparison.Ordinal);
        Assert.Contains("Text", hover.Markdown, StringComparison.Ordinal);
        Assert.Equal("Text", text.Substring(hover.Span.Start, hover.Span.Length));
    }

    [Fact]
    public void Hovering_an_attached_property_name_reports_the_member_type()
    {
        var text = Doc("  <TextBlock Grid.Row=\"1\" />");

        var hover = Hover(text, "<TextBlock Grid.Ro");

        Assert.NotNull(hover);
        Assert.Contains("System.Int32", hover!.Markdown, StringComparison.Ordinal);
        Assert.Equal("Grid.Row", text.Substring(hover.Span.Start, hover.Span.Length));
    }

    [Fact]
    public void Hovering_an_unknown_attribute_name_reports_nothing()
    {
        Assert.Null(Hover(Doc("  <TextBlock Bogus=\"1\" />"), "<TextBlock Bog"));
    }

    // ---- Markup extensions --------------------------------------------------------------------

    [Fact]
    public void Hovering_a_markup_extension_name_reports_its_description()
    {
        var text = Doc("  <TextBlock Text=\"{StaticResource AccentBrush}\" />");

        var hover = Hover(text, "{StaticReso");

        Assert.NotNull(hover);
        Assert.Contains("StaticResource", hover!.Markdown, StringComparison.Ordinal);
        Assert.Contains("resource", hover.Markdown, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("StaticResource", text.Substring(hover.Span.Start, hover.Span.Length));
    }

    [Fact]
    public void Every_known_markup_extension_has_a_description()
    {
        foreach (var name in new[]
                 { "Binding", "x:Bind", "StaticResource", "ThemeResource", "TemplateBinding", "x:Null", "CustomResource" })
        {
            var text = Doc("  <TextBlock Text=\"{" + name + "}\" />");

            var hover = Hover(text, "\"{" + name[..2]);

            Assert.NotNull(hover);
            Assert.Contains(name, hover!.Markdown, StringComparison.Ordinal);
        }
    }

    // The extension table is static, so this half of hover works with no project at all.
    [Fact]
    public void Markup_extension_hover_needs_no_project_but_element_hover_does()
    {
        var text = Doc("  <TextBlock Text=\"{Binding Label}\" />");

        Assert.NotNull(HoverBuilder.Build(XamlDocument.Parse(text), At(text, "{Bind"), null));
        Assert.Null(HoverBuilder.Build(XamlDocument.Parse(text), At(text, "<TextBlo"), null));
    }

    [Fact]
    public void An_unknown_markup_extension_name_reports_nothing()
    {
        Assert.Null(Hover(Doc("  <TextBlock Text=\"{Whatever Foo}\" />"), "{Whate"));
    }

    // ---- XML doc summaries --------------------------------------------------------------------

    [Fact]
    public void Hovering_an_element_name_shows_the_types_xml_doc_summary()
    {
        var text = DocumentedDoc("  <docs:DockPanelLite Edge=\"Left\" />");

        var hover = Hover(text, "<docs:DockPan", LazyDocumented.Value);

        Assert.NotNull(hover);
        Assert.Contains("Fixture.Docs.DockPanelLite", hover!.Markdown, StringComparison.Ordinal);
        Assert.Contains("A panel that docks its content to one edge of its parent.", hover.Markdown, StringComparison.Ordinal);
        Assert.Equal("docs:DockPanelLite", text.Substring(hover.Span.Start, hover.Span.Length));
    }

    [Fact]
    public void Hovering_an_attribute_name_shows_the_members_xml_doc_summary()
    {
        var text = DocumentedDoc("  <docs:DockPanelLite Edge=\"Left\" />");

        var hover = Hover(text, "<docs:DockPanelLite Ed", LazyDocumented.Value);

        Assert.NotNull(hover);
        Assert.Contains("Edge : System.String", hover!.Markdown, StringComparison.Ordinal);
        Assert.Contains("The edge to dock against, as a string.", hover.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("A panel that docks", hover.Markdown, StringComparison.Ordinal); // the member's summary, not the type's
        Assert.Equal("Edge", text.Substring(hover.Span.Start, hover.Span.Length));
    }

    // The Markdown contract: a fenced signature line, then a prose paragraph ONLY when there is
    // a summary to show - an undocumented member must not grow an empty paragraph.
    [Fact]
    public void Hovering_an_undocumented_member_shows_the_signature_and_no_prose()
    {
        var text = DocumentedDoc("  <docs:DockPanelLite Width=\"1\" />");

        var hover = Hover(text, "<docs:DockPanelLite Wid", LazyDocumented.Value);

        Assert.NotNull(hover);
        Assert.Equal("```xaml\nWidth : System.Double\n```", hover!.Markdown);
    }

    // ---- Everywhere else ----------------------------------------------------------------------

    [Fact]
    public void Hovering_plain_text_or_an_attribute_value_reports_nothing()
    {
        var text = Doc("  <TextBlock Text=\"hello\">body text</TextBlock>");

        Assert.Null(Hover(text, "hell"));
        Assert.Null(Hover(text, "body t"));
    }

    [Fact]
    public void Hover_never_throws_at_any_offset_of_any_document()
    {
        foreach (var text in new[]
                 {
                     string.Empty,
                     "not xaml",
                     Doc("  <TextBlock Text=\"{Binding Foo, Mode=OneWay}\" Grid.Row=\"1\" />"),
                     "<Page><Grid attr=</Page>",
                     "<a b=\"{",
                 })
        {
            for (int offset = -2; offset <= text.Length + 2; offset++)
            {
                HoverBuilder.Build(XamlDocument.Parse(text), offset, LazyRestored.Value);
            }
        }
    }
}
