using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.CodeActions;
using UnoLsp.Parsing;

// See DiagnosticsPublisher.cs for why this alias is needed: System (via ImplicitUsings) puts
// System.Range in scope under the simple name "Range", and a using-alias-directive always wins
// over a using-namespace-directive for the same simple name.
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/codeAction</c> for the "xaml" language, offering <c>quickfix</c> actions only.
/// A thin adapter over <see cref="QuickFixProvider"/>, exactly like <see cref="HoverHandler"/> is
/// over <c>HoverBuilder</c>: every decision about what can be repaired and how lives in the pure
/// provider, and this class only converts protocol coordinates into document offsets and
/// <see cref="TextChange"/>s back into <see cref="TextEdit"/>s.
///
/// <b>The provider recomputes the diagnostics rather than trusting the request context.</b> The
/// client's copy is whatever the last <c>publishDiagnostics</c> gave it, which can be a debounce
/// tick behind the document; an edit computed against a stale span corrupts markup instead of
/// repairing it. The context's diagnostics are still used, but only for what they are actually
/// authoritative about: identity. Each returned action links back to the client's own
/// <see cref="Diagnostic"/> objects (matched on code, among those overlapping the requested
/// range), which is what lets VS Code attach the lightbulb to the right squiggle and clear the
/// entry from the Problems panel when the fix is applied.
///
/// <c>ResolveProvider</c> is false: every action carries its complete <see cref="WorkspaceEdit"/>
/// up front. The edits are cheap to compute - one analyzer pass the publisher already runs on
/// every keystroke - so deferring them to a resolve round trip would buy nothing and cost a
/// message.
///
/// Wrapped in try/catch like every other handler here. A code-action request fires on every cursor
/// move in a file that has a squiggle, and a failed one surfaces in VS Code as an error toast; an
/// empty list (no lightbulb) is always the better failure.
/// </summary>
public sealed class CodeActionHandler : CodeActionHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly WorkspaceIndexerHost _workspace;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch block below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public CodeActionHandler(
        DocumentStore store, WorkspaceIndexerHost workspace, ILanguageServerFacade? server = null)
    {
        _store = store;
        _workspace = workspace;
        _server = server;
    }

    public override Task<CommandOrCodeActionContainer?> Handle(
        CodeActionParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult<CommandOrCodeActionContainer?>(new CommandOrCodeActionContainer());
            }

            int start = CompletionHandler.ToOffset(document.Text, request.Range.Start);
            int end = CompletionHandler.ToOffset(document.Text, request.Range.End);

            // Null when the workspace hasn't finished indexing, or the document sits outside every
            // known project: the provider then offers only the fixes that need no metadata (the
            // conditional-namespace ones, duplicate attributes, end tags) - the same degradation
            // ladder completion and diagnostics already climb.
            var project = _workspace.ContextFor(request.TextDocument.Uri.GetFileSystemPath());

            var fixes = QuickFixProvider.GetFixes(
                XamlDocument.Parse(document.Text),
                project,
                new Span(start, Math.Max(0, end - start)));

            var actions = fixes
                .Select(fix => new CommandOrCodeAction(ToCodeAction(request, document.Text, fix)))
                .ToArray();

            return Task.FromResult<CommandOrCodeActionContainer?>(new CommandOrCodeActionContainer(actions));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/codeAction", ex);
            return Task.FromResult<CommandOrCodeActionContainer?>(new CommandOrCodeActionContainer());
        }
    }

    // ResolveProvider is false, so the client never sends a resolve request; this exists only
    // because the base class requires it. Echoing the action back is the correct no-op - the same
    // shape CompletionHandler's item-resolve overload takes.
    public override Task<CodeAction> Handle(CodeAction request, CancellationToken cancellationToken) =>
        Task.FromResult(request);

    private static CodeAction ToCodeAction(CodeActionParams request, string text, QuickFix fix)
    {
        // In document order, which is what LSP requires of a multi-edit response; the provider
        // guarantees the changes within one fix are disjoint.
        var edits = fix.Changes
            .OrderBy(change => change.Span.Start)
            .Select(change => new TextEdit
            {
                Range = DiagnosticsPublisher.ToRange(text, change.Span),
                NewText = change.NewText,
            })
            .ToArray();

        return new CodeAction
        {
            Title = fix.Title,
            Kind = CodeActionKind.QuickFix,
            IsPreferred = fix.IsPreferred,
            Diagnostics = new Container<Diagnostic>(LinkedDiagnostics(request, fix.DiagnosticCode)),
            Edit = new WorkspaceEdit
            {
                Changes = new Dictionary<DocumentUri, IEnumerable<TextEdit>>
                {
                    [request.TextDocument.Uri] = edits,
                },
            },
        };
    }

    /// <summary>
    /// The client's own diagnostics this action repairs: those whose code matches and whose range
    /// overlaps the requested one. Matching on code alone would over-link when a document has two
    /// diagnostics of the same code; the range test narrows it to the ones the client was actually
    /// asking about, which is the same set the provider drew its fixes from.
    /// </summary>
    private static List<Diagnostic> LinkedDiagnostics(CodeActionParams request, string code)
    {
        var linked = new List<Diagnostic>();
        if (request.Context?.Diagnostics is not { } diagnostics)
        {
            return linked;
        }

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Code is { IsString: true } value &&
                string.Equals(value.String, code, StringComparison.Ordinal) &&
                Overlaps(diagnostic.Range, request.Range))
            {
                linked.Add(diagnostic);
            }
        }

        return linked;
    }

    private static bool Overlaps(Range? left, Range? right)
    {
        if (left is null || right is null)
        {
            return false;
        }

        return Compare(left.Start, right.End) <= 0 && Compare(right.Start, left.End) <= 0;
    }

    private static int Compare(Position left, Position right) =>
        left.Line != right.Line ? left.Line.CompareTo(right.Line) : left.Character.CompareTo(right.Character);

    protected override CodeActionRegistrationOptions CreateRegistrationOptions(
        CodeActionCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
            CodeActionKinds = new Container<CodeActionKind>(CodeActionKind.QuickFix),
            ResolveProvider = false,
        };
}
