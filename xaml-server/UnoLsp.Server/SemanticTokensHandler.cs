using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.SemanticTokens;
using UnoLsp.Parsing;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/semanticTokens</c> (full and range) for the "xaml" language.
///
/// A thin adapter over <see cref="SemanticTokenClassifier"/>, which is pure and holds every rule
/// about what is worth classifying. This class only maps the classifier's document-absolute spans
/// onto the protocol's per-line encoding and declares the legend.
///
/// The legend is made entirely of STANDARD LSP token types and modifiers, so no client-side
/// contribution is needed: VS Code already maps <c>class</c>, <c>property</c>, <c>event</c>,
/// <c>enumMember</c>, <c>variable</c>, <c>macro</c> and <c>namespace</c> (plus the
/// <c>defaultLibrary</c> and <c>declaration</c> modifiers) onto every theme's existing colors, and
/// vscode-languageclient wires the request up from the server's advertised capability alone.
///
/// Delta is deliberately not implemented: <c>Full</c> is advertised as a plain <c>true</c>, which
/// tells the client to keep asking for the whole document. Classifying a page is one parse plus a
/// linear walk - cheaper than the bookkeeping a delta would need, and a delta computed against a
/// stale document is a corrupt highlight rather than a slow one.
/// </summary>
public sealed class SemanticTokensHandler : SemanticTokensHandlerBase
{
    private const string LanguageId = "xaml";

    /// <summary>
    /// The wire legend. Order matters and must stay stable: a token's type and modifiers travel as
    /// INDEXES into these two containers, so reordering them silently re-colors every token in
    /// every open document.
    /// </summary>
    private static readonly SemanticTokensLegend TokenLegend = new()
    {
        TokenTypes = new Container<SemanticTokenType>(
            SemanticTokenType.Class,
            SemanticTokenType.Property,
            SemanticTokenType.Event,
            SemanticTokenType.EnumMember,
            SemanticTokenType.Variable,
            SemanticTokenType.Macro,
            SemanticTokenType.Namespace),
        TokenModifiers = new Container<SemanticTokenModifier>(
            SemanticTokenModifier.DefaultLibrary,
            SemanticTokenModifier.Declaration),
    };

    private readonly DocumentStore _store;
    private readonly WorkspaceIndexerHost _workspace;

    // Null only when this handler is constructed outside a running server (the tests do this).
    private readonly ILanguageServerFacade? _server;

    public SemanticTokensHandler(
        DocumentStore store, WorkspaceIndexerHost workspace, ILanguageServerFacade? server = null)
    {
        _store = store;
        _workspace = workspace;
        _server = server;
    }

    protected override Task Tokenize(
        SemanticTokensBuilder builder, ITextDocumentIdentifierParams identifier, CancellationToken cancellationToken)
    {
        try
        {
            // Everything is computed BEFORE the first Push. The builder delta-encodes each token
            // against the previous one, so a half-filled builder is worse than an empty one: the
            // catch below has to be able to yield "no tokens", not "the first half of them".
            foreach (var (line, character, length, type, modifiers) in Encode(identifier))
            {
                builder.Push(line, character, length, type, modifiers);
            }
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/semanticTokens", ex);
        }

        return Task.CompletedTask;
    }

    private List<(int Line, int Character, int Length, SemanticTokenType Type, SemanticTokenModifier[] Modifiers)> Encode(
        ITextDocumentIdentifierParams identifier)
    {
        var encoded = new List<(int, int, int, SemanticTokenType, SemanticTokenModifier[])>();

        var document = _store.Get(identifier.TextDocument.Uri);
        if (document is null)
        {
            return encoded;
        }

        // Null when the workspace hasn't finished indexing, or the document lives outside every
        // known project: the classifier then answers with the pure-syntax tokens only.
        var project = _workspace.ContextFor(identifier.TextDocument.Uri.GetFileSystemPath());

        foreach (var token in SemanticTokenClassifier.Classify(XamlDocument.Parse(document.Text), project))
        {
            var range = DiagnosticsPublisher.ToRange(document.Text, token.Span);

            // The protocol has no representation for a token that crosses a line boundary. None of
            // the classifier's rules can produce one (every span covers a single name or literal),
            // but a pathological document must degrade to a missing highlight, not a corrupt one.
            if (range.Start.Line != range.End.Line)
            {
                continue;
            }

            int length = range.End.Character - range.Start.Character;
            if (length <= 0)
            {
                continue;
            }

            encoded.Add((range.Start.Line, range.Start.Character, length, ToTokenType(token.Type), ToModifiers(token.Modifiers)));
        }

        return encoded;
    }

    protected override Task<SemanticTokensDocument> GetSemanticTokensDocument(
        ITextDocumentIdentifierParams @params, CancellationToken cancellationToken) =>
        Task.FromResult(new SemanticTokensDocument(TokenLegend));

    private static SemanticTokenType ToTokenType(XamlTokenType type) => type switch
    {
        XamlTokenType.Class => SemanticTokenType.Class,
        XamlTokenType.Property => SemanticTokenType.Property,
        XamlTokenType.Event => SemanticTokenType.Event,
        XamlTokenType.EnumMember => SemanticTokenType.EnumMember,
        XamlTokenType.Variable => SemanticTokenType.Variable,
        XamlTokenType.Macro => SemanticTokenType.Macro,
        XamlTokenType.Namespace => SemanticTokenType.Namespace,
        _ => SemanticTokenType.Variable,
    };

    private static SemanticTokenModifier[] ToModifiers(XamlTokenModifier modifiers)
    {
        if (modifiers == XamlTokenModifier.None)
        {
            return Array.Empty<SemanticTokenModifier>();
        }

        var result = new List<SemanticTokenModifier>(2);
        if (modifiers.HasFlag(XamlTokenModifier.DefaultLibrary))
        {
            result.Add(SemanticTokenModifier.DefaultLibrary);
        }

        if (modifiers.HasFlag(XamlTokenModifier.Declaration))
        {
            result.Add(SemanticTokenModifier.Declaration);
        }

        return result.ToArray();
    }

    protected override SemanticTokensRegistrationOptions CreateRegistrationOptions(
        SemanticTokensCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
            Legend = TokenLegend,
            Full = true,
            Range = true,
        };
}
