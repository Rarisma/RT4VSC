using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.Formatting;
using UnoLsp.Parsing;

// See DiagnosticsPublisher.cs for why this alias is needed: System (via ImplicitUsings) puts
// System.Range in scope under the simple name "Range", and a using-alias-directive always wins
// over a using-namespace-directive for the same simple name.

using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace UnoLsp.Server;

/// <summary>
/// <c>textDocument/formatting</c> for the "xaml" language: reformats the whole document via
/// <see cref="XamlFormatter"/> and returns it as a single whole-document <see cref="TextEdit"/>
/// (simpler and just as correct as computing a minimal diff, and every other handler in this
/// server already favors simple/robust over minimal).
///
/// <see cref="FormatOptions"/> is built from two sources: the <c>rt4vsc.xaml.format.*</c>
/// configuration section (pushed by the client via <c>workspace/didChangeConfiguration</c> and
/// exposed here through <see cref="ILanguageServerConfiguration"/>) for
/// <see cref="FormatOptions.AttributesPerLineThreshold"/>/<see cref="FormatOptions.OrderAttributes"/>,
/// and the LSP request's own <see cref="FormattingOptions"/> (editor-local tab size/spaces) for
/// <see cref="FormatOptions.IndentSize"/>/<see cref="FormatOptions.UseSpaces"/> - the same split
/// VS Code itself uses between workspace settings and per-request formatting options.
///
/// Wrapped in try/catch like every other handler here: a formatting request must never crash the
/// server or corrupt a document - <see cref="XamlFormatter.Format"/> already never throws and
/// no-ops on malformed input, but a failure anywhere else in this handler degrades to "no edits"
/// rather than propagating.
/// </summary>
public sealed class FormattingHandler : DocumentFormattingHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly ILanguageServerConfiguration _configuration;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public FormattingHandler(
        DocumentStore store, ILanguageServerConfiguration configuration, ILanguageServerFacade? server = null)
    {
        _store = store;
        _configuration = configuration;
        _server = server;
    }

    public override Task<TextEditContainer?> Handle(DocumentFormattingParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult<TextEditContainer?>(new TextEditContainer());
            }

            var options = FormattingSupport.ReadOptions(_configuration, request.Options);
            string formatted = XamlFormatter.Format(document.Text, options);
            if (string.Equals(formatted, document.Text, StringComparison.Ordinal))
            {
                return Task.FromResult<TextEditContainer?>(new TextEditContainer());
            }

            var edit = new TextEdit { Range = FormattingSupport.FullRange(document.Text), NewText = formatted };
            return Task.FromResult<TextEditContainer?>(new TextEditContainer(new[] { edit }));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/formatting", ex);
            return Task.FromResult<TextEditContainer?>(new TextEditContainer());
        }
    }

    protected override DocumentFormattingRegistrationOptions CreateRegistrationOptions(
        DocumentFormattingCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
        };
}

/// <summary>
/// <c>textDocument/rangeFormatting</c> for the "xaml" language. Unlike
/// <see cref="FormattingHandler"/> above, this one emits NARROW edits:
/// <see cref="XamlFormatter.ComputeRangeEdits"/> reprints only the outermost elements the
/// selection contains entirely, and each of those becomes its own <see cref="TextEdit"/> over
/// that element's original span. Everything outside them is left alone, so an untouched part of
/// the file is never rewritten - which also means the client's undo history, folding and cursor
/// positions survive a Format Selection intact.
///
/// The edits are disjoint and already in document order (guaranteed by
/// <see cref="XamlFormatter.ComputeRangeEdits"/>), which is exactly what LSP requires of a
/// multi-edit response. Edits whose text is unchanged are dropped, so a selection that is
/// already formatted answers with no edits at all rather than a no-op rewrite.
/// </summary>
public sealed class DocumentRangeFormattingHandler : DocumentRangeFormattingHandlerBase
{
    private const string LanguageId = "xaml";

    private readonly DocumentStore _store;
    private readonly ILanguageServerConfiguration _configuration;

    // Null only when this handler is constructed outside a running server (the tests do this).
    // Injected so the catch blocks below can report a swallowed exception instead of losing it -
    // see ServerLog.
    private readonly ILanguageServerFacade? _server;

    public DocumentRangeFormattingHandler(
        DocumentStore store, ILanguageServerConfiguration configuration, ILanguageServerFacade? server = null)
    {
        _store = store;
        _configuration = configuration;
        _server = server;
    }

    public override Task<TextEditContainer> Handle(DocumentRangeFormattingParams request, CancellationToken cancellationToken)
    {
        try
        {
            var document = _store.Get(request.TextDocument.Uri);
            if (document is null)
            {
                return Task.FromResult(new TextEditContainer());
            }

            var options = FormattingSupport.ReadOptions(_configuration, request.Options);
            int start = CompletionHandler.ToOffset(document.Text, request.Range.Start);
            int end = CompletionHandler.ToOffset(document.Text, request.Range.End);

            var edits = XamlFormatter.ComputeRangeEdits(document.Text, start, end, options)
                .Where(e => !string.Equals(Slice(document.Text, e.Span), e.NewText, StringComparison.Ordinal))
                .Select(e => new TextEdit
                {
                    Range = DiagnosticsPublisher.ToRange(document.Text, e.Span),
                    NewText = e.NewText,
                })
                .ToArray();

            return Task.FromResult(new TextEditContainer(edits));
        }
        catch (Exception ex)
        {
            ServerLog.Error(_server, "textDocument/rangeFormatting", ex);
            return Task.FromResult(new TextEditContainer());
        }
    }

    // Spans come from the very text being sliced, so this only ever clamps defensively - the
    // same tolerance DiagnosticsPublisher.ToRange applies to an offset past the end.
    private static string Slice(string text, Span span)
    {
        int start = Math.Clamp(span.Start, 0, text.Length);
        int end = Math.Clamp(span.End, start, text.Length);
        return text.Substring(start, end - start);
    }

    protected override DocumentRangeFormattingRegistrationOptions CreateRegistrationOptions(
        DocumentRangeFormattingCapability capability,
        ClientCapabilities clientCapabilities) =>
        new()
        {
            DocumentSelector = TextDocumentSelector.ForLanguage(LanguageId),
        };
}

/// <summary>Option-reading/range-building code shared by both formatting handlers above.</summary>
internal static class FormattingSupport
{
    /// <summary>
    /// Reads <c>rt4vsc.xaml.format.attributesPerLineThreshold</c>/<c>rt4vsc.xaml.format.orderAttributes</c>
    /// from the pushed workspace configuration (falling back to <see cref="FormatOptions"/>'s own
    /// defaults when unset or unparsable - e.g. before the client has sent any configuration at
    /// all), and layers the LSP request's own <see cref="FormattingOptions"/>
    /// (<c>tabSize</c>/<c>insertSpaces</c>) on top for indentation.
    /// </summary>
    public static FormatOptions ReadOptions(ILanguageServerConfiguration configuration, FormattingOptions? requestOptions)
    {
        var defaults = new FormatOptions();

        int threshold = int.TryParse(
            configuration["rt4vsc:xaml:format:attributesPerLineThreshold"], out var parsedThreshold)
            ? parsedThreshold
            : defaults.AttributesPerLineThreshold;

        bool orderAttributes = bool.TryParse(
            configuration["rt4vsc:xaml:format:orderAttributes"], out var parsedOrder)
            ? parsedOrder
            : defaults.OrderAttributes;

        int indentSize = requestOptions is { TabSize: > 0 } ? requestOptions.TabSize : defaults.IndentSize;
        bool useSpaces = requestOptions?.InsertSpaces ?? defaults.UseSpaces;

        return new FormatOptions(indentSize, useSpaces, threshold, orderAttributes);
    }

    public static Range FullRange(string text)
    {
        text ??= string.Empty;
        return DiagnosticsPublisher.ToRange(text, new Span(0, text.Length));
    }
}
