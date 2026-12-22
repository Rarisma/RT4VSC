using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using UnoLsp.Features.Navigation;
using UnoLsp.Metadata;
using UnoLsp.Parsing;
using UnoLsp.Server;
using UnoLsp.Tests.Metadata;
using LspRange = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace UnoLsp.Tests.Server;

/// <summary>
/// The rename handler's protocol-side half: turning a resolver span into an LSP Range against the
/// text the CLIENT actually holds.
///
/// This is a regression suite. The bug it pins: the resolver derived every
/// occurrence's offset from disk, while the handler measured that offset's Range in the editor's
/// buffer. Open a file, type one extra line above the target without saving, and the two texts
/// disagree by that line's length - so prepareRename highlighted the key while rename replaced
/// something else entirely (one case produced a multi-line Range spanning
/// <c>n"\n  &lt;Sol</c>). Both sides now read through one <c>Func&lt;string, string?&gt;</c>, so
/// the two can no longer disagree - which is exactly what the first test asserts.
///
/// Built directly, without an LSP container, like <see cref="WatchedFilesHandlerTests"/>:
/// <see cref="RenameHandler.ComputeRename"/> and <see cref="RenameHandler.TextProviderFor"/> are
/// public for that reason (see their doc comments).
/// </summary>
public class RenameHandlerTests
{
    private static readonly Lazy<ProjectContext> LazyMiniproject = new(BuildMiniproject);

    private static ProjectContext BuildMiniproject() => new()
    {
        CsprojPath = Path.Combine(MiniprojectFixture.FixtureRoot, "Mini.csproj"),
        RootNamespace = "Mini.App",
        Sources = SourceIndex.Scan(MiniprojectFixture.FixtureFiles("*.cs")),
        Xaml = XamlIndex.Scan(MiniprojectFixture.FixtureFiles("*.xaml")),
    };

    private static string AppXamlPath => Path.Combine(MiniprojectFixture.FixtureRoot, "App.xaml");
    private static string MainPageXamlPath => Path.Combine(MiniprojectFixture.FixtureRoot, "MainPage.xaml");

    // Long enough that a Range mis-measured by its length cannot coincidentally still read
    // "AccentBrush".
    private const string UnsavedPrefix = "<!-- an unsaved comment line, not on disk -->\n";

    /// <summary>The text an LSP client would replace for <paramref name="range"/> - the same
    /// line/character walk VS Code does when it applies a WorkspaceEdit.</summary>
    private static string TextInRange(string text, LspRange range)
    {
        var lines = text.Split('\n');
        int start = LineStart(lines, range.Start.Line) + range.Start.Character;
        int end = LineStart(lines, range.End.Line) + range.End.Character;
        return text[start..end];
    }

    private static int LineStart(string[] lines, int line)
    {
        int offset = 0;
        for (int i = 0; i < line && i < lines.Length; i++)
        {
            offset += lines[i].Length + 1; // + the '\n' the split removed
        }

        return offset;
    }

    private static void AssertSameRange(LspRange expected, LspRange actual)
    {
        Assert.Equal(
            (expected.Start.Line, expected.Start.Character, expected.End.Line, expected.End.Character),
            (actual.Start.Line, actual.Start.Character, actual.End.Line, actual.End.Character));
    }

    [Fact]
    public void PrepareRename_and_rename_agree_on_the_range_when_the_document_has_unsaved_edits()
    {
        // MainPage.xaml, open in the editor with one line typed above the {StaticResource} usage
        // and not yet saved.
        string buffer = UnsavedPrefix + File.ReadAllText(MainPageXamlPath);
        var uri = DocumentUri.FromFileSystemPath(MainPageXamlPath);

        var store = new DocumentStore();
        store.Open(uri, buffer, version: 1);

        int caret = buffer.IndexOf("{StaticResource AccentBrush}", StringComparison.Ordinal)
            + "{StaticResource Acc".Length;

        // textDocument/prepareRename - what the editor highlights and seeds the edit box with.
        var prepared = RenameResolver.Prepare(XamlDocument.Parse(buffer), caret, LazyMiniproject.Value);
        Assert.NotNull(prepared);
        Assert.Equal("AccentBrush", prepared!.OldName);
        var prepareRange = DiagnosticsPublisher.ToRange(buffer, prepared.Span);

        // textDocument/rename - what the editor actually applies.
        var workspaceEdit = RenameHandler.ComputeRename(
            buffer, caret, "MainBrush", LazyMiniproject.Value, RenameHandler.TextProviderFor(store));

        Assert.NotNull(workspaceEdit);
        var mainPageEdit = Assert.Single(workspaceEdit!.Changes![uri]);

        AssertSameRange(prepareRange, mainPageEdit.Range);
        Assert.Equal("MainBrush", mainPageEdit.NewText);

        // And, independently of prepareRename: the range names the old key text in the very
        // buffer the client will apply it to. Before the fix this was measured in the disk copy
        // and landed one line short.
        Assert.Equal("AccentBrush", TextInRange(buffer, mainPageEdit.Range));
    }

    [Fact]
    public void A_rename_from_a_dirty_buffer_still_edits_the_right_text_in_the_files_that_are_not_open()
    {
        string buffer = UnsavedPrefix + File.ReadAllText(MainPageXamlPath);
        var mainPageUri = DocumentUri.FromFileSystemPath(MainPageXamlPath);
        var appUri = DocumentUri.FromFileSystemPath(AppXamlPath);

        var store = new DocumentStore();
        store.Open(mainPageUri, buffer, version: 1); // App.xaml is NOT open

        int caret = buffer.IndexOf("{StaticResource AccentBrush}", StringComparison.Ordinal)
            + "{StaticResource Acc".Length;

        var workspaceEdit = RenameHandler.ComputeRename(
            buffer, caret, "MainBrush", LazyMiniproject.Value, RenameHandler.TextProviderFor(store));

        Assert.NotNull(workspaceEdit);
        var declarationEdit = Assert.Single(workspaceEdit!.Changes![appUri]);

        // A file that isn't open falls back to disk on BOTH sides, so its own ranges are
        // unaffected by another document's unsaved state.
        Assert.Equal("AccentBrush", TextInRange(File.ReadAllText(AppXamlPath), declarationEdit.Range));
        Assert.Equal("MainBrush", declarationEdit.NewText);
    }

    [Fact]
    public void A_caret_on_nothing_renameable_produces_no_workspace_edit()
    {
        string buffer = File.ReadAllText(MainPageXamlPath);
        var store = new DocumentStore();
        store.Open(DocumentUri.FromFileSystemPath(MainPageXamlPath), buffer, version: 1);

        int caret = buffer.IndexOf("<Grid>", StringComparison.Ordinal) + 2;

        Assert.Null(RenameHandler.ComputeRename(
            buffer, caret, "Whatever", LazyMiniproject.Value, RenameHandler.TextProviderFor(store)));
    }

    [Fact]
    public void The_document_store_text_provider_reports_open_buffers_and_nothing_else()
    {
        var store = new DocumentStore();
        store.Open(DocumentUri.FromFileSystemPath(MainPageXamlPath), "buffered", version: 1);

        var provider = RenameHandler.TextProviderFor(store);

        Assert.Equal("buffered", provider(MainPageXamlPath));
        Assert.Null(provider(AppXamlPath)); // not open -> the caller reads disk
    }
}
