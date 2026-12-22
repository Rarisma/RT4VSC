using UnoLsp.Metadata;

namespace UnoLsp.Tests.Metadata;

/// <summary>
/// Shared access to the `fixtures/multiproject` folder - the two-project App + class-library
/// layout project references exist for. Copied to the test assembly's output directory by the same
/// `<Content Include="fixtures/**" .../>` item that carries `fixtures/miniproject` (see
/// <see cref="MiniprojectFixture"/> for the full explanation of that mechanism).
///
/// Shape:
///   App/App.csproj        RootNamespace Multi.App, ProjectReference -> ..\Lib\Lib.csproj
///   App/MainPage.xaml     uses lib:Gauge, lib:Gauge.Pulse and {StaticResource LibBrush}
///   App/Controls/SuperGauge.cs   : Gauge  - the cross-project base chain
///   Lib/Lib.csproj        RootNamespace Multi.Lib
///   Lib/Controls/Gauge.cs        : Control, one property + one RegisterAttached DP
///   Lib/Themes/Generic.xaml      x:Key="LibBrush"
///
/// One indexer is built per call rather than shared: <see cref="ProjectContext.Assemblies"/> is
/// mutable, and several tests set a catalog on the App context, so a shared instance would leak
/// that across xunit's parallel test classes.
/// </summary>
internal static class MultiprojectFixture
{
    public static string FixtureRoot { get; } = Path.Combine(AppContext.BaseDirectory, "fixtures", "multiproject");

    public static string AppDir => Path.Combine(FixtureRoot, "App");
    public static string LibDir => Path.Combine(FixtureRoot, "Lib");

    public static string AppMainPageXaml => Path.Combine(AppDir, "MainPage.xaml");
    public static string LibGaugeSource => Path.Combine(LibDir, "Controls", "Gauge.cs");

    public static async Task<WorkspaceIndexer> IndexAsync()
    {
        var indexer = new WorkspaceIndexer(new[] { FixtureRoot });
        await indexer.InitializeAsync();
        return indexer;
    }

    /// <summary>The App project's context (the one that carries the ProjectReference).</summary>
    public static async Task<ProjectContext> AppContextAsync() =>
        (await IndexAsync()).ContextFor(AppMainPageXaml)!;

    /// <summary>The referenced class library's own context.</summary>
    public static async Task<ProjectContext> LibContextAsync() =>
        (await IndexAsync()).ContextFor(LibGaugeSource)!;
}
