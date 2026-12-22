using UnoLsp.Metadata;

namespace UnoLsp.Tests.Metadata;

/// <summary>
/// A throwaway two-project workspace built to exercise ONE thing: the RootNamespace-prefixed hop
/// in the three-step type lookup both <c>CompletionEngine.MarkupExtensions.ResolveBindType</c> and
/// <c>DefinitionResolver.ResolveBindType</c> perform (those two
/// steps are otherwise uncovered - the shared miniproject/multiproject fixtures only ever spell their
/// members' types out in full, so step 1 answered every lookup).
///
/// A C# member's declared type is indexed as the verbatim syntax text the developer wrote, which
/// in real code is usually the SHORT name - <c>public Widget? Item { get; set; }</c>, with a
/// <c>using</c> supplying the namespace. <see cref="SourceIndex"/> keys types by full name and
/// knows nothing about usings, so the short spelling only resolves through the two fallback steps
/// this fixture is shaped around:
///
/// <list type="bullet">
/// <item>step 2 - the OWN project's RootNamespace: <c>Own</c> is typed <c>Gadget</c>, which lives
///   at <c>HopApp.Gadget</c>;</item>
/// <item>step 3 - each REFERENCED project's own RootNamespace against its own sources:
///   <c>Item</c> is typed <c>Widget</c>, which lives at <c>HopLib.Widget</c> in the library.</item>
/// </list>
///
/// Built through the real <see cref="WorkspaceIndexer"/>, like <see cref="MultiprojectFixture"/>
/// and for the same reason: <see cref="ProjectContext.ReferencedProjects"/> is only ever populated
/// by the indexer's own link pass, so a hand-built context would silently prove nothing.
/// </summary>
internal sealed class RootNamespaceHopFixture : IDisposable
{
    private RootNamespaceHopFixture(string root, ProjectContext app)
    {
        Root = root;
        App = app;
    }

    public string Root { get; }

    /// <summary>The App project's context - the one that carries the ProjectReference.</summary>
    public ProjectContext App { get; }

    public string GadgetSourcePath => Path.Combine(Root, "App", "Gadget.cs");
    public string WidgetSourcePath => Path.Combine(Root, "Lib", "Widget.cs");

    /// <summary>An App-side XAML document with the code-behind class this fixture's members hang
    /// off, ready for an <c>{x:Bind ...}</c> body.</summary>
    public static string AppDoc(string body) =>
        "<Page x:Class=\"HopApp.MainPage\"\n" +
        "      xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"\n" +
        "      xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">\n" +
        body + "\n</Page>";

    public static async Task<RootNamespaceHopFixture> CreateAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "unolsp-rootns-hop-" + Guid.NewGuid().ToString("N"));
        var appDir = Path.Combine(root, "App");
        var libDir = Path.Combine(root, "Lib");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(libDir);

        File.WriteAllText(Path.Combine(appDir, "App.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <RootNamespace>HopApp</RootNamespace>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Lib\Lib.csproj" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(Path.Combine(libDir, "Lib.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <RootNamespace>HopLib</RootNamespace>
              </PropertyGroup>
            </Project>
            """);

        // Both members are typed with the BARE type name, the way real code with a using would
        // be - that is the whole point of the fixture.
        File.WriteAllText(Path.Combine(appDir, "MainPage.xaml.cs"),
            """
            namespace HopApp;
            public sealed partial class MainPage
            {
                public Widget? Item { get; set; }
                public Gadget? Own { get; set; }
            }
            """);

        File.WriteAllText(Path.Combine(appDir, "Gadget.cs"),
            """
            namespace HopApp;
            public class Gadget
            {
                public string Tag { get; set; } = "";
            }
            """);

        File.WriteAllText(Path.Combine(libDir, "Widget.cs"),
            """
            namespace HopLib;
            public class Widget
            {
                public string Caption { get; set; } = "";
            }
            """);

        var indexer = new WorkspaceIndexer(new[] { root });
        await indexer.InitializeAsync();

        return new RootNamespaceHopFixture(root, indexer.ContextFor(Path.Combine(appDir, "App.csproj"))!);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // A leftover temp directory is not worth failing a test over.
        }
    }
}
