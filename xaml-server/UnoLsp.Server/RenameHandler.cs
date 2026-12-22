using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.Navigation;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/rename</c> for the "xaml" language. A thin adapter over
/// <see cref="RenameResolver.Rename"/>, exactly like <see cref="DefinitionHandler"/> is over
/// <see cref="Features.Navigation.DefinitionResolver.ResolveAt"/>: every rename rule lives in
/// <see cref="RenameResolver"/>, which is pure and therefore testable without an LSP harness -
/// this class only maps a protocol position to a document offset, and a
/// <see cref="RenameResolver"/>'s list of <see cref="FileEdit"/>s to the protocol's
/// <see cref="WorkspaceEdit"/> shape.
///
/// Wrapped in try/catch like every other handler here: a failed rename request surfaces to the
/// user as an error toast, and "nothing renamed" is always the better failure than that.
/// </summary>
public sealed class RenameHandler : RenameHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly WorkspaceIndexerHost _workspace;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public RenameHandler(
        DocumentStore store, WorkspaceIndexerHost workspace, ILanguageServerFacade? server = null)
    {
        _store = store;
        _workspace = workspace;
        _server = server;
    }

    public override Task<WorkspaceEdit?> Handle(RenameParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult<WorkspaceEdit?>(null);
            }

            var project = _workspace.ContextFor(request.TextDocument.Uri.GetFileSystemPath());
            if (project is null)
            {
                return Task.FromResult<WorkspaceEdit?>(null);
            }

            int offset = CompletionHandler.ToOffset(document.Text, request.Position);

            return Task.FromResult(ComputeRename(
                document.Text, offset, request.NewName, project, TextProviderFor(_store), _server));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/rename", ex);
            return Task.FromResult<WorkspaceEdit?>(null);
        }
    }

    /// <summary>
    /// The whole rename computation, from the document's text to the protocol's
    /// <see cref="WorkspaceEdit"/> (null when nothing is renameable at
    /// <paramref name="offset"/>) - the seam <see cref="Handle"/> is a two-line wrapper over, and
    /// the one place that keeps offsets and text in step.
    ///
    /// <para><paramref name="textProvider"/> is threaded into BOTH halves: the resolver derives
    /// and validates every occurrence's offset from its text, and
    /// <see cref="ToWorkspaceEdit"/> measures every LSP Range in the very same text. That
    /// identity is the fix. It used to be that the resolver read disk while this handler measured
    /// ranges in the <see cref="DocumentStore"/>'s buffer, so a file with an unsaved edit ABOVE
    /// the rename target produced a Range shifted by the length of that edit - a rename that
    /// replaced whatever text happened to sit at the shifted position, corrupting the document.
    /// Both sides now read through one provider, so a shifted buffer shifts both together.</para>
    ///
    /// <para>Public rather than internal so the test project needs no InternalsVisibleTo - the
    /// same convention <see cref="DiagnosticsPublisher.ToRange"/> already follows.</para>
    /// </summary>
    public static WorkspaceEdit? ComputeRename(
        string documentText,
        int offset,
        string newName,
        ProjectContext project,
        Func<string, string?> textProvider,
        ILanguageServerFacade? server = null)
    {
        var edits = RenameResolver.Rename(
            XamlDocument.Parse(documentText), offset, newName, project, textProvider);

        return edits.Count == 0 ? null : ToWorkspaceEdit(edits, textProvider, server);
    }

    /// <summary>A text provider over <paramref name="store"/>: an open document's current buffer
    /// text, or null for a file that isn't open (which every consumer reads as "go to disk").
    /// Public for the same no-InternalsVisibleTo reason as <see cref="ComputeRename"/>.</summary>
    public static Func<string, string?> TextProviderFor(DocumentStore store) =>
        filePath =>
        {
            try
            {
                return store.Get(DocumentUri.FromFileSystemPath(filePath))?.Text;
            }
            catch
            {
                // A path this DocumentUri factory rejects is simply not an open document.
                return null;
            }
        };

    /// <summary>
    /// Groups <paramref name="edits"/> by target file into a <see cref="WorkspaceEdit.Changes"/>
    /// map, keyed by <see cref="DocumentUri"/>. Each edit's document-absolute <see cref="Span"/>
    /// is converted to an LSP <c>Range</c> using that same file's text as
    /// <paramref name="textProvider"/> reports it - which is, by construction, the same text
    /// <see cref="RenameResolver.Rename"/> computed the span from. See
    /// <see cref="ComputeRename"/> for why that has to hold.
    /// </summary>
    public static WorkspaceEdit ToWorkspaceEdit(
        IReadOnlyList<FileEdit> edits, Func<string, string?> textProvider, ILanguageServerFacade? server)
    {
        var changes = new Dictionary<DocumentUri, IEnumerable<TextEdit>>();

        foreach (var group in edits.GroupBy(e => e.FilePath, StringComparer.Ordinal))
        {
            var uri = DocumentUri.FromFileSystemPath(group.Key);
            string text = TextFor(group.Key, textProvider, server);

            changes[uri] = group
                .Select(edit => new TextEdit
                {
                    Range = DiagnosticsPublisher.ToRange(text, edit.Span),
                    NewText = edit.NewText,
                })
                .ToList();
        }

        return new WorkspaceEdit { Changes = changes };
    }

    /// <summary><paramref name="filePath"/>'s text as <paramref name="textProvider"/> reports it,
    /// falling back to disk when it has none.</summary>
    private static string TextFor(string filePath, Func<string, string?> textProvider, ILanguageServerFacade? server)
    {
        try
        {
            return textProvider(filePath) ?? File.ReadAllText(filePath);
        }
        catch (Exception ex)
        {
            ServerLog.Error(server, "reading rename target " + filePath, ex);

            // The target file vanished or became unreadable between when RenameResolver.Rename
            // validated it and now - fall back to an empty range (0,0) for this file's edits
            // rather than dropping the whole multi-file rename over one bad file.
            return string.Empty;
        }
    }

    protected override RenameRegistrationOptions CreateRegistrationOptions(
        RenameCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
            PrepareProvider = true,
        };
}

/// <summary>
/// <c>textDocument/prepareRename</c> for the "xaml" language. A thin adapter over
/// <see cref="RenameResolver.Prepare"/>: tells the client whether the symbol under the cursor can
/// be renamed at all (returning null when it can't, per the LSP spec, rather than an error - VS
/// Code silently disables the Rename Symbol command in that case) and, when it can, the exact
/// range to highlight plus the current name as the edit box's placeholder text.
///
/// Its range is measured in the open buffer's own text - the same text
/// <see cref="RenameResolver.Prepare"/> classified the caret in, and (since that file is by
/// definition open, so <see cref="RenameHandler.TextProviderFor"/> hands back this very buffer)
/// the same text <see cref="RenameHandler"/> measures its edit ranges in. So prepareRename's
/// highlight and rename's edit for one caret always cover the same characters, in a dirty buffer
/// as much as a clean one. That is why this handler needs no provider of its own: it reads no
/// file.
///
/// Registered alongside <see cref="RenameHandler"/> (both need
/// <see cref="RenameRegistrationOptions.PrepareProvider"/> set so the client knows to call this
/// handler before offering Rename Symbol at all) but as its own handler class, since
/// <c>textDocument/rename</c> and <c>textDocument/prepareRename</c> are two distinct
/// <c>OmniSharp.Extensions.LanguageServer.Protocol.Document</c> handler base types - a single
/// class cannot inherit both.
/// </summary>
public sealed class PrepareRenameHandler : PrepareRenameHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly WorkspaceIndexerHost _workspace;
    private readonly ILanguageServerFacade? _server;

    public PrepareRenameHandler(
        DocumentStore store, WorkspaceIndexerHost workspace, ILanguageServerFacade? server = null)
    {
        _store = store;
        _workspace = workspace;
        _server = server;
    }

    public override Task<RangeOrPlaceholderRange?> Handle(PrepareRenameParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult<RangeOrPlaceholderRange?>(null);
            }

            var project = _workspace.ContextFor(request.TextDocument.Uri.GetFileSystemPath());
            if (project is null)
            {
                return Task.FromResult<RangeOrPlaceholderRange?>(null);
            }

            int offset = CompletionHandler.ToOffset(document.Text, request.Position);
            var target = RenameResolver.Prepare(XamlDocument.Parse(document.Text), offset, project);
            if (target is null)
            {
                return Task.FromResult<RangeOrPlaceholderRange?>(null);
            }

            var range = DiagnosticsPublisher.ToRange(document.Text, target.Span);
            var placeholder = new PlaceholderRange { Range = range, Placeholder = target.OldName };
            return Task.FromResult<RangeOrPlaceholderRange?>(new RangeOrPlaceholderRange(placeholder));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/prepareRename", ex);
            return Task.FromResult<RangeOrPlaceholderRange?>(null);
        }
    }

    protected override RenameRegistrationOptions CreateRegistrationOptions(
        RenameCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
            PrepareProvider = true,
        };
}
