using System.Collections.Concurrent;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using UnoLsp.Features.Diagnostics;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

// System (from ImplicitUsings) puts System.Range in scope under the simple name "Range"; this
// alias makes the unqualified name in this file resolve to the LSP Range type instead - a
// using-alias-directive always wins over a using-namespace-directive for the same simple name.
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace UnoLsp.Server;

/// <summary>
/// Runs every analyzer over a document on every change and publishes the combined
/// result via <c>textDocument/publishDiagnostics</c>, debounced 300 ms per document (a
/// <see cref="CancellationTokenSource"/> swap keyed by <see cref="DocumentUri"/>) so a burst of
/// keystrokes triggers only one analysis pass. Publishing an empty diagnostics list is exactly
/// what clears stale squiggles once a document becomes clean again - no special-casing needed.
/// The one case that does need saying out loud is a CLOSED document (see
/// <see cref="DocumentEvents.DocumentClosed"/>): it sends no further changes, so nothing would
/// ever supersede what was last published for it, and the close path clears it explicitly.
///
/// Registered as a DI singleton and force-activated from <see cref="Program.Configure"/>'s
/// <c>OnStarted</c> hook: it isn't an <c>IJsonRpcHandler</c> (it handles no requests), so
/// nothing else in the pipeline would ever resolve it, and a never-resolved DI singleton is
/// simply never constructed. Forcing that resolution once, after the server has started, is
/// what runs this class's constructor and wires the <see cref="DocumentEvents.DocumentChanged"/>
/// and <see cref="DocumentEvents.DocumentClosed"/> subscriptions. See Program.Configure for why
/// <c>OnStarted</c> specifically (the DI container - and with it, the running server - doesn't
/// exist yet while <c>Configure</c> itself runs).
/// </summary>
public sealed class DiagnosticsPublisher
{
    private const int DebounceMilliseconds = 300;

    private readonly Action<PublishDiagnosticsParams> _publish;
    private readonly WorkspaceIndexerHost _workspace;
    private readonly ConcurrentDictionary<DocumentUri, CancellationTokenSource> _pending = new();

    // Null only in the test-seam construction below; used solely to report swallowed exceptions.
    private readonly ILanguageServerFacade? _server;

    public DiagnosticsPublisher(DocumentEvents events, ILanguageServerFacade server, WorkspaceIndexerHost workspace)
        : this(events, workspace, parameters => server.TextDocument.PublishDiagnostics(parameters), server)
    {
    }

    /// <summary>
    /// Test seam: the same wiring, with the publish sink injected instead of taken from the LSP
    /// facade. <see cref="ILanguageServerFacade"/> is far too large to stub, and the behavior worth
    /// pinning here - which parameters get published, and when - is entirely on this side of that
    /// call. Public rather than internal so the test project needs no InternalsVisibleTo.
    /// </summary>
    public DiagnosticsPublisher(
        DocumentEvents events,
        WorkspaceIndexerHost workspace,
        Action<PublishDiagnosticsParams> publish,
        ILanguageServerFacade? server = null)
    {
        _publish = publish;
        _workspace = workspace;
        _server = server;
        events.DocumentChanged += OnDocumentChanged;
        events.DocumentClosed += OnDocumentClosed;
    }

    /// <summary>
    /// A closed document never sends another change, so nothing would ever
    /// supersede the diagnostics already on screen for it - they would sit in the Problems panel
    /// for the rest of the session. Two things happen here: the pending debounce is cancelled (a
    /// publish landing after the close would re-create exactly the stale entry this is clearing),
    /// and an empty list is published, which is how LSP says "this document has no problems".
    /// </summary>
    private void OnDocumentClosed(DocumentUri uri)
    {
        try
        {
            if (_pending.TryRemove(uri, out var pending))
            {
                pending.Cancel();
                pending.Dispose();
            }

            _publish(new PublishDiagnosticsParams
            {
                Uri = uri,
                Diagnostics = new Container<Diagnostic>(),
            });
        }
        catch (Exception ex)
        {
            // Same posture as the publish path below: a transport failure while clearing must
            // never propagate into the sync handler that raised the close event.
            ServerLog.Error(_server, "clearing diagnostics for " + uri, ex);
        }
    }

    private void OnDocumentChanged(Document document)
    {
        var cts = new CancellationTokenSource();

        // Swap in the new CTS, cancelling+disposing whatever was pending for this document so
        // only the most recent edit's debounce timer ever fires.
        _pending.AddOrUpdate(document.Uri, cts, (_, previous) =>
        {
            previous.Cancel();
            previous.Dispose();
            return cts;
        });

        _ = PublishAfterDebounceAsync(document, cts.Token);
    }

    private async Task PublishAfterDebounceAsync(Document document, CancellationToken token)
    {
        try
        {
            await Task.Delay(DebounceMilliseconds, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                return;
            }

            Publish(document);
        }
        catch (OperationCanceledException)
        {
            // Expected: a newer edit to the same document superseded this one before the
            // debounce window elapsed.
        }
        catch (Exception ex)
        {
            // An analyzer bug or a transport failure while publishing must never crash the
            // server, and must never tear down the DocumentChanged subscription for later
            // edits - this handler runs detached from the event that raised it. It is also the
            // one catch here most likely to be hiding a real bug, so it gets logged.
            ServerLog.Error(_server, "publishing diagnostics for " + document.Uri, ex);
        }
    }

    private void Publish(Document document)
    {
        var xamlDocument = XamlDocument.Parse(document.Text);

        // Null when the workspace hasn't finished indexing, or the document sits outside every
        // known project - the metadata pass then simply doesn't run, exactly as in completion.
        var project = _workspace.ContextFor(document.Uri.GetFileSystemPath());
        var diagnostics = Analyze(xamlDocument, project);

        var lspDiagnostics = diagnostics
            .Select(d => new Diagnostic
            {
                Range = ToRange(document.Text, d.Span),
                Severity = ToLspSeverity(d.Severity),
                Code = d.Code,
                Message = d.Message,
                Source = "unolsp",
            })
            .ToArray();

        _publish(new PublishDiagnosticsParams
        {
            Uri = document.Uri,
            Version = document.Version,
            Diagnostics = lspDiagnostics,
        });
    }

    /// <summary>
    /// The full analyzer set for one document, in publish order.
    ///
    /// <see cref="WellFormednessAnalyzer"/> and <see cref="UnoConditionalAnalyzer"/> always run:
    /// both are pure XML/namespace checks that need no project, so a brand new file gets them on
    /// the first keystroke, before any restore or workspace scan has landed.
    /// <see cref="MetadataAnalyzer"/> always runs too, but answers a different SUBSET depending on
    /// what the project context has: with assemblies loaded it reports all of UNO0101-UNO0105;
    /// without them (no restore yet, or no project at all) it reports only the two that need no
    /// catalog - duplicate x:Name/x:Key, which are pure syntax. That gating lives inside the
    /// analyzer, which is the only place that knows which of its checks depend on metadata.
    ///
    /// Public and static so the composition itself is testable without an LSP harness - the
    /// zero-false-positive acceptance check over a stock Uno-style page runs through exactly this
    /// method, not a reimplementation of it.
    /// </summary>
    public static IReadOnlyList<XamlDiagnostic> Analyze(XamlDocument doc, ProjectContext? project)
    {
        var diagnostics = new List<XamlDiagnostic>();
        diagnostics.AddRange(WellFormednessAnalyzer.Analyze(doc));
        diagnostics.AddRange(UnoConditionalAnalyzer.Analyze(doc));

        diagnostics.AddRange(MetadataAnalyzer.Analyze(doc, project));

        return diagnostics;
    }

    private static DiagnosticSeverity ToLspSeverity(XamlDiagnosticSeverity severity) => severity switch
    {
        XamlDiagnosticSeverity.Error => DiagnosticSeverity.Error,
        XamlDiagnosticSeverity.Warning => DiagnosticSeverity.Warning,
        XamlDiagnosticSeverity.Hint => DiagnosticSeverity.Hint,
        _ => DiagnosticSeverity.Error,
    };

    /// <summary>
    /// Converts a document-absolute <see cref="Span"/> into an LSP <c>Range</c> (0-based
    /// line/character positions) via a line-starts table computed from <paramref name="text"/>.
    /// Reused by every later handler that needs to report a position (hover, completion,
    /// symbols, ...). Never throws: an offset beyond the end of <paramref name="text"/> (e.g.
    /// because the document changed between when a span was computed and when it's rendered)
    /// clamps to the last valid position instead.
    /// </summary>
    public static Range ToRange(string text, Span span)
    {
        text ??= string.Empty;
        int[] lineStarts = ComputeLineStarts(text);
        return new Range(
            ToPosition(lineStarts, text.Length, span.Start),
            ToPosition(lineStarts, text.Length, span.End));
    }

    // lineStarts[i] is the offset of the first character of (0-based) line i. Line breaks are
    // recognized on '\n' only - for "\r\n" the '\r' is counted as the last character of the
    // preceding line, which is the conventional behavior and matches how VS Code itself reports
    // positions for CRLF documents.
    private static int[] ComputeLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return starts.ToArray();
    }

    private static Position ToPosition(int[] lineStarts, int textLength, int offset)
    {
        int clamped = Math.Clamp(offset, 0, textLength);

        int line = Array.BinarySearch(lineStarts, clamped);
        if (line < 0)
        {
            // BinarySearch returns the bitwise complement of the index of the first element
            // greater than the target; the line containing `clamped` is the one just before it.
            line = ~line - 1;
        }

        line = Math.Max(line, 0);
        int character = clamped - lineStarts[line];
        return new Position(line, character);
    }
}
