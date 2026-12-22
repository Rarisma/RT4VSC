using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.Completion;
using UnoLsp.Parsing;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/completion</c> for the "xaml" language.
///
/// The trigger characters cover every place a XAML completion is worth volunteering without the
/// user asking: '&lt;' (element name), ' ' (attribute name), '=' and '"' (attribute value), '{'
/// (markup extension), '.' (attached property / property element / bind path), ':' (prefix).
/// Everything past that is the client's job - VS Code filters the returned list against whatever
/// the user has typed, so <see cref="CompletionEngine"/> deliberately returns the whole candidate
/// set for the context rather than pre-filtering it.
///
/// A fresh <see cref="CompletionEngine"/> per request is intentional: it holds no state beyond the
/// project context it was handed, and the context itself can be swapped out from under it by a
/// background re-index at any moment. Constructing one costs a field assignment.
///
/// Wrapped in try/catch like every other handler here: a completion request is the most frequent
/// request an editor makes, and a failed one surfaces to the user as an error notification. An
/// empty list is always the better answer.
/// </summary>
public sealed class CompletionHandler : CompletionHandlerBase
{
    private const string LanguageId = "xaml";

    // '/' is here for the closing-tag arm: typing it right after '<' is not a word character, so
    // without a trigger the suggest widget the '<' opened just closes again and the one candidate
    // the engine has for "</" is never shown.
    private static readonly Container<string> TriggerCharacters =
        new("<", "/", ".", "{", "=", "\"", ":", " ");

    private readonly DocumentStore _store;
    private readonly WorkspaceIndexerHost _workspace;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public CompletionHandler(
        DocumentStore store, WorkspaceIndexerHost workspace, ILanguageServerFacade? server = null)
    {
        _store = store;
        _workspace = workspace;
        _server = server;
    }

    public override Task<CompletionList> Handle(CompletionParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult(new CompletionList());
            }

            int offset = ToOffset(document.Text, request.Position);

            // Null when the workspace hasn't finished indexing, or the document sits outside every
            // known project: the engine then answers with XML-level directives only.
            var project = _workspace.ContextFor(request.TextDocument.Uri.GetFileSystemPath());

            var items = new CompletionEngine(project)
                .GetCompletions(XamlDocument.Parse(document.Text), offset);

            return Task.FromResult(new CompletionList(items.Select(ToCompletionItem)));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/completion", ex);
            return Task.FromResult(new CompletionList());
        }
    }

    // ResolveProvider is false, so the client never sends a resolve request; this exists only
    // because the base class requires it. Echoing the item back is the correct no-op.
    public override Task<CompletionItem> Handle(CompletionItem request, CancellationToken cancellationToken) =>
        Task.FromResult(request);

    private static CompletionItem ToCompletionItem(CompletionItemModel model) => new()
    {
        Label = model.Label,
        Kind = ToCompletionItemKind(model.Kind),
        InsertText = model.InsertText ?? model.Label,
        // Null leaves the client defaulting FilterText to the label, which is right for every
        // unprefixed candidate; the engine only sets it where the label alone would mis-filter.
        FilterText = model.FilterText,
        // Null likewise leaves the client sorting by label; the engine sets a rank prefix only in
        // the contexts where kind-grouped or declaration order beats alphabetical.
        SortText = model.SortText,
        Detail = model.Detail,
        Documentation = model.Documentation is null ? null : new StringOrMarkupContent(model.Documentation),
    };

    private static CompletionItemKind ToCompletionItemKind(CompletionItemModelKind kind) => kind switch
    {
        CompletionItemModelKind.Element => CompletionItemKind.Class,
        CompletionItemModelKind.Property => CompletionItemKind.Property,
        CompletionItemModelKind.Event => CompletionItemKind.Event,
        CompletionItemModelKind.AttachedProperty => CompletionItemKind.Property,
        CompletionItemModelKind.EnumValue => CompletionItemKind.EnumMember,
        CompletionItemModelKind.ResourceKey => CompletionItemKind.Reference,
        CompletionItemModelKind.MarkupExtension => CompletionItemKind.Class,
        CompletionItemModelKind.Namespace => CompletionItemKind.Module,
        CompletionItemModelKind.BindPath => CompletionItemKind.Field,
        CompletionItemModelKind.ElementReference => CompletionItemKind.Reference,
        _ => CompletionItemKind.Text,
    };

    /// <summary>
    /// The inverse of <see cref="DiagnosticsPublisher.ToRange"/>: an LSP (0-based line, character)
    /// position back to a document offset. Line breaks are counted on '\n' only, matching how
    /// ToRange builds its line table, so the two round-trip. Out-of-range lines and characters
    /// clamp rather than throw - a position can arrive that refers to a newer document version
    /// than the one the store holds.
    /// </summary>
    public static int ToOffset(string text, Position position)
    {
        text ??= string.Empty;

        int line = 0;
        int offset = 0;
        while (line < position.Line && offset < text.Length)
        {
            int newline = text.IndexOf('\n', offset);
            if (newline < 0)
            {
                return text.Length;
            }

            offset = newline + 1;
            line++;
        }

        if (line < position.Line)
        {
            return text.Length;
        }

        int lineEnd = text.IndexOf('\n', offset);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        return Math.Clamp(offset + Math.Max(position.Character, 0), offset, lineEnd);
    }

    protected override CompletionRegistrationOptions CreateRegistrationOptions(
        CompletionCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
            TriggerCharacters = TriggerCharacters,
            ResolveProvider = false,
        };
}
