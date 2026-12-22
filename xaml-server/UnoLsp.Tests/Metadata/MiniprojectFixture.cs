namespace UnoLsp.Tests.Metadata;

/// <summary>
/// Shared access to the `fixtures/miniproject` folder used by SourceIndexTests, XamlIndexTests,
/// and WorkspaceIndexerTests. The fixture files are plain content, copied to the test assembly's
/// own output directory by UnoLsp.Tests.csproj's `<Content Include="fixtures/**" .../>` item
/// (and excluded from compilation there by the paired `<Compile Remove="fixtures/**" />`, since
/// the fixture project's own .cs files would otherwise be picked up by the test project's
/// default globbing and fail to compile as part of UnoLsp.Tests itself).
/// </summary>
internal static class MiniprojectFixture
{
    public static string FixtureRoot { get; } = Path.Combine(AppContext.BaseDirectory, "fixtures", "miniproject");

    public static IEnumerable<string> FixtureFiles(string pattern) =>
        Directory.EnumerateFiles(FixtureRoot, pattern, SearchOption.AllDirectories);
}
