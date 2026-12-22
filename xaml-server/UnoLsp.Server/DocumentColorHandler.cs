using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.Colors;
using UnoLsp.Parsing;

// See DiagnosticsPublisher.cs for why this alias is needed: System (via ImplicitUsings) puts
// System.Range in scope under the simple name "Range", and a using-alias-directive always wins
// over a using-namespace-directive for the same simple name.
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/documentColor</c> for the "xaml" language: every color literal
/// <see cref="ColorExtractor.Extract"/> recognizes, as an LSP <see cref="ColorInformation"/> so
/// the client draws an inline swatch (and, on click, a color picker) at each one. All the
/// recognition logic lives in <see cref="ColorExtractor"/>, which is pure and therefore testable
/// without an LSP harness - this class only maps a document to a
/// <see cref="Parsing.XamlDocument"/>/<see cref="Metadata.ProjectContext"/> pair and a
/// <see cref="ColorOccurrence"/> back onto the protocol's 0-1-float color shape, exactly the split
/// <see cref="HoverHandler"/> uses over <c>HoverBuilder</c>.
///
/// Wrapped in try/catch like every other handler here: a failed request must never surface as an
/// error toast, and an empty swatch list is always the safer answer than a half-populated one.
/// </summary>
public sealed class DocumentColorHandler : DocumentColorHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly WorkspaceIndexerHost _workspace;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public DocumentColorHandler(DocumentStore store, WorkspaceIndexerHost workspace, ILanguageServerFacade? server = null)
    {
        _store = store;
        _workspace = workspace;
        _server = server;
    }

    public override Task<Container<ColorInformation>?> Handle(DocumentColorParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult<Container<ColorInformation>?>(new Container<ColorInformation>());
            }

            // Null when the workspace hasn't finished indexing, or the document lives outside
            // every known project: ColorExtractor then answers only via the name heuristic - see
            // its class doc comment's rule 2.
            var project = _workspace.ContextFor(request.TextDocument.Uri.GetFileSystemPath());

            var occurrences = ColorExtractor.Extract(XamlDocument.Parse(document.Text), project);

            var infos = occurrences
                .Select(o => new ColorInformation
                {
                    Range = DiagnosticsPublisher.ToRange(document.Text, o.Span),
                    Color = ToDocumentColor(o.Color),
                })
                .ToArray();

            return Task.FromResult<Container<ColorInformation>?>(new Container<ColorInformation>(infos));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/documentColor", ex);
            return Task.FromResult<Container<ColorInformation>?>(new Container<ColorInformation>());
        }
    }

    protected override DocumentColorRegistrationOptions CreateRegistrationOptions(
        ColorProviderCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
        };

    internal static DocumentColor ToDocumentColor(RgbaColor color) => new()
    {
        Red = color.R / 255.0,
        Green = color.G / 255.0,
        Blue = color.B / 255.0,
        Alpha = color.A / 255.0,
    };
}

/// <summary>
/// <c>textDocument/colorPresentation</c> for the "xaml" language: given a color (possibly edited
/// in the client's picker) and the range of the literal <see cref="DocumentColorHandler"/> found
/// it at, returns the alternate spellings <see cref="ColorExtractor.Presentations"/> offers for
/// it - each as a <see cref="TextEdit"/> replacing that same range.
///
/// This request shares the ONE <c>colorProvider</c> server capability
/// <see cref="DocumentColorHandler"/> registers: <c>ColorPresentationHandlerBase</c>'s base class
/// implements no <c>IRegistration&lt;,&gt;</c> at all (unlike, say, the range-formatting handler
/// alongside <c>FormattingHandler</c>, which genuinely is a second, independent server
/// capability) - LSP's <c>colorProvider</c> field covers both requests together, so there is no
/// <c>CreateRegistrationOptions</c> to override here.
///
/// The original syntax to spell the (possibly new) color back in is re-derived from the document
/// text at <see cref="ColorPresentationParams.Range"/> rather than trusted from any prior request
/// - this request carries no such hint, only the range and the (possibly edited) color.
/// </summary>
public sealed class ColorPresentationHandler : ColorPresentationHandlerBase
{
    private readonly DocumentStore _store;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch block below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public ColorPresentationHandler(DocumentStore store, ILanguageServerFacade? server = null)
    {
        _store = store;
        _server = server;
    }

    public override Task<Container<ColorPresentation>> Handle(ColorPresentationParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult(new Container<ColorPresentation>());
            }

            var color = new RgbaColor(
                ToByte(request.Color.Red),
                ToByte(request.Color.Green),
                ToByte(request.Color.Blue),
                ToByte(request.Color.Alpha));

            // Best-effort re-derivation of the ORIGINAL literal's syntax, so the presentation
            // list orders itself the same way it would have right after Extract found this
            // literal. A range that no longer matches any parseable literal (the document changed
            // underneath the picker, or this is a fresh insertion) just falls back to
            // ColorSyntax's default (HexRgb) - Presentations degrades gracefully either way.
            int start = CompletionHandler.ToOffset(document.Text, request.Range.Start);
            int end = CompletionHandler.ToOffset(document.Text, request.Range.End);
            string original = start >= 0 && end >= start && end <= document.Text.Length
                ? document.Text.Substring(start, end - start)
                : string.Empty;
            ColorExtractor.TryParse(original, out _, out var originalSyntax);

            var presentations = ColorExtractor.Presentations(color, originalSyntax)
                .Select(label => new ColorPresentation
                {
                    Label = label,
                    TextEdit = new TextEdit { Range = request.Range, NewText = label },
                })
                .ToArray();

            return Task.FromResult(new Container<ColorPresentation>(presentations));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/colorPresentation", ex);
            return Task.FromResult(new Container<ColorPresentation>());
        }
    }

    private static byte ToByte(double channel01) =>
        (byte)Math.Round(Math.Clamp(channel01, 0.0, 1.0) * 255.0, MidpointRounding.AwayFromZero);
}
