using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using UnoLsp.Metadata;

namespace UnoLsp.Tests;

/// <summary>
/// Roslyn-compiled synthetic metadata catalogs shared by the feature test suites (the
/// completion tests, and the metadata-diagnostics tests, which need the same WinUI-shaped
/// type surface). Extends the technique AssemblyExtractorTests introduced: compile C#
/// source to a real .dll in the temp directory, then read it back through the production
/// <see cref="AssemblyExtractor"/> - so the catalog under test is built by exactly the same code
/// path a real project's assemblies take, not by hand-constructed <see cref="XamlTypeInfo"/>s.
///
/// <see cref="WinUi"/> is compiled once per test-assembly run (a thread-safe <see cref="Lazy{T}"/>,
/// since xunit runs test classes in parallel).
/// </summary>
internal static class TestCatalogs
{
    /// <summary>
    /// A miniature Microsoft.UI.Xaml surface: enough shape for every rule the completion engine
    /// applies. `Panel` is abstract (element completion must exclude it); `RowDefinitionCollection`
    /// gives `Grid` a non-primitive property (so `Grid.RowDefinitions` is a property-element
    /// candidate); `Grid.Get/SetRow` is the attached-property pair (and `Grid.Get/SetIsSticky` a
    /// bool-typed one and `Grid.Get/SetDock` an enum-typed one, for the attached-value
    /// branch); `IsHitTestVisible` is the instance bool
    /// for `True|False`; `Visibility` is the enum; `Tapped` is the event. `Page` exists so a
    /// stock Uno-style page's ROOT element resolves too - the zero-diagnostics acceptance
    /// test would otherwise report the root itself as an unknown element; `DataTemplate` likewise,
    /// for the x:Name namescope tests.
    /// </summary>
    public const string WinUiFixtureSource = """
        namespace Microsoft.UI.Xaml
        {
            public class DependencyObject { }
            public class UIElement : DependencyObject { public bool IsHitTestVisible { get; set; } }
            public class FrameworkElement : UIElement { public double Width { get; set; } }
            public enum Visibility { Visible, Collapsed }
            public class DataTemplate : DependencyObject { }
        }
        namespace Microsoft.UI.Xaml.Controls
        {
            public class Control : Microsoft.UI.Xaml.FrameworkElement { }
            public class Page : Control { }
            public abstract class Panel : Microsoft.UI.Xaml.FrameworkElement { }
            public class RowDefinitionCollection { }
            public enum Dock { Left, Top, Right, Bottom }
            public class TextBlock : Microsoft.UI.Xaml.FrameworkElement
            {
                public string Text { get; set; } = "";
                public Microsoft.UI.Xaml.Visibility Visibility { get; set; }
                public event System.EventHandler Tapped;
            }
            public class Grid : Microsoft.UI.Xaml.FrameworkElement
            {
                public RowDefinitionCollection RowDefinitions { get; } = new RowDefinitionCollection();
                public static int GetRow(Microsoft.UI.Xaml.UIElement e) => 0;
                public static void SetRow(Microsoft.UI.Xaml.UIElement e, int v) { }
                public static bool GetIsSticky(Microsoft.UI.Xaml.UIElement e) => false;
                public static void SetIsSticky(Microsoft.UI.Xaml.UIElement e, bool v) { }
                public static Dock GetDock(Microsoft.UI.Xaml.UIElement e) => Dock.Left;
                public static void SetDock(Microsoft.UI.Xaml.UIElement e, Dock v) { }
            }
        }
        """;

    private static readonly Lazy<MetadataCatalog> LazyWinUi =
        new(() => CatalogFrom(WinUiFixtureSource, "Synthetic.WinUI"));

    /// <summary>The synthetic WinUI catalog described by <see cref="WinUiFixtureSource"/>.</summary>
    public static MetadataCatalog WinUi => LazyWinUi.Value;

    /// <summary>Compiles <paramref name="code"/> to a real assembly in the temp directory and
    /// returns its path. Fails the test if compilation fails.</summary>
    public static string CompileToDll(string code, string assemblyName)
    {
        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var compilation = CSharpCompilation.Create(
            assemblyName,
            new[] { CSharpSyntaxTree.ParseText(code) },
            new[]
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(Path.Combine(runtimeDirectory, "System.Runtime.dll")),
            },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dll");
        var result = compilation.Emit(path);
        Assert.True(
            result.Success,
            "Fixture compilation failed: " +
            string.Join("; ", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }

    /// <summary>Compiles <paramref name="code"/> and reads it back into a catalog through the
    /// production extractor.</summary>
    public static MetadataCatalog CatalogFrom(string code, string assemblyName) =>
        MetadataCatalog.FromTypes(AssemblyExtractor.Extract(CompileToDll(code, assemblyName)));

    /// <summary>
    /// A source-only custom control in the same <c>Mini.App.Controls</c> namespace the miniproject
    /// fixture uses, declaring one member of each shape a SOURCE member's verbatim type text can
    /// take (<see cref="MetadataCatalog.ResolveEnumType"/>'s three branches):
    ///
    /// - <c>Fade</c>: UNQUALIFIED, and a WinUI enum's simple name - the by-simple-name fallback's
    ///   whole reason to exist.
    /// - <c>Foreign</c>: QUALIFIED, and NOT a catalog type, but sharing a simple name with one.
    ///   This is the false-positive shape: a project-local <c>Probe.Models.Visibility</c>
    ///   must never be judged against <c>Microsoft.UI.Xaml.Visibility</c>.
    /// - <c>Dial</c>: unqualified, matching a simple name a test catalog can make AMBIGUOUS by
    ///   declaring two WinUI enums called <c>Mode</c>.
    ///
    /// Never compiled - <see cref="SourceIndex"/> is a syntax-only scanner, so the two type names
    /// that resolve to nothing are exactly the point.
    /// </summary>
    public const string GaugeSource = """
        namespace Mini.App.Controls;
        public partial class Gauge : Control
        {
            public Visibility Fade { get; set; }
            public Probe.Models.Visibility Foreign { get; set; }
            public Mode Dial { get; set; }
        }
        """;

    /// <summary>
    /// A <see cref="ProjectContext"/> over <paramref name="files"/> - each written into a fresh
    /// temp directory and scanned by the production <see cref="SourceIndex"/> - with
    /// <paramref name="catalog"/> as its assemblies (null for the not-yet-restored rung). The same
    /// technique <c>ProjectContextTests</c> uses for its own source fixtures, shared here because
    /// the diagnostics, completion and semantic-token suites all need the same source-only shapes.
    /// </summary>
    public static ProjectContext ProjectFrom(MetadataCatalog? catalog, params (string FileName, string Code)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);

        var paths = new List<string>();
        foreach (var (fileName, code) in files)
        {
            var path = Path.Combine(dir, fileName);
            File.WriteAllText(path, code);
            paths.Add(path);
        }

        return new ProjectContext
        {
            CsprojPath = Path.Combine(dir, "Mini.csproj"),
            RootNamespace = "Mini.App",
            Assemblies = catalog,
            Sources = SourceIndex.Scan(paths),
            Xaml = XamlIndex.Scan(Array.Empty<string>()),
        };
    }
}
