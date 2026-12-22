using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using UnoLsp.Parsing;
using UnoLsp.Server;

namespace UnoLsp.Tests;

public class DiagnosticsPublisherTests
{
    // ---- A closed document's diagnostics are cleared -------------------------

    // Exercised through the publish-sink constructor overload rather than an ILanguageServerFacade
    // stub: everything worth pinning (which parameters are published, and that the pending
    // debounce never fires afterwards) happens on this side of that call.
    private static (DocumentEvents Events, List<PublishDiagnosticsParams> Published) Wire()
    {
        var events = new DocumentEvents();
        var published = new List<PublishDiagnosticsParams>();

        // The publisher is kept alive by its own event subscriptions on `events`, which the
        // caller holds - no local is needed for it.
        _ = new DiagnosticsPublisher(
            events,
            new WorkspaceIndexerHost(),
            parameters =>
            {
                lock (published)
                {
                    published.Add(parameters);
                }
            });

        return (events, published);
    }

    [Fact]
    public async Task Closing_a_document_publishes_an_empty_diagnostic_list_for_it()
    {
        var (events, published) = Wire();
        var uri = DocumentUri.From("file:///tmp/unolsp-tests/Closed.xaml");

        events.RaiseDocumentClosed(uri);

        await Task.Delay(50);

        var cleared = Assert.Single(published);
        Assert.Equal(uri, cleared.Uri);
        Assert.Empty(cleared.Diagnostics);
    }

    // The debounce is the reason the close path has to cancel as well as clear: a publish that
    // lands after the close re-creates exactly the stale entry the close was clearing.
    [Fact]
    public async Task Closing_a_document_cancels_the_analysis_still_pending_for_it()
    {
        var (events, published) = Wire();
        var uri = DocumentUri.From("file:///tmp/unolsp-tests/Broken.xaml");

        // Well-formedness alone (no project needed) would report UNO0001 for this text.
        events.RaiseDocumentChanged(new Document(uri, "<Page><Grid></Page>", 1));
        events.RaiseDocumentClosed(uri);

        await Task.Delay(900); // comfortably past the 300 ms debounce window

        var cleared = Assert.Single(published);
        Assert.Empty(cleared.Diagnostics);
    }

    [Fact]
    public async Task An_edit_still_publishes_its_diagnostics_when_no_close_intervenes()
    {
        var (events, published) = Wire();
        var uri = DocumentUri.From("file:///tmp/unolsp-tests/Still-open.xaml");

        events.RaiseDocumentChanged(new Document(uri, "<Page><Grid></Page>", 1));

        await Task.Delay(900);

        var parameters = Assert.Single(published);
        Assert.Contains(parameters.Diagnostics, d => d.Code == "UNO0001");
    }

    [Fact]
    public void ToRange_finds_line_and_character_for_a_span_on_the_second_line()
    {
        const string text = "line one\nline two\nline three";
        int lineTwoStart = text.IndexOf('\n') + 1;
        int start = text.IndexOf("two", StringComparison.Ordinal);

        var range = DiagnosticsPublisher.ToRange(text, new Span(start, "two".Length));

        Assert.Equal(1, range.Start.Line);
        Assert.Equal(start - lineTwoStart, range.Start.Character);
        Assert.Equal(1, range.End.Line);
        Assert.Equal(start - lineTwoStart + "two".Length, range.End.Character);
    }

    [Fact]
    public void ToRange_clamps_a_span_past_end_of_text_instead_of_throwing()
    {
        const string text = "short";

        var range = DiagnosticsPublisher.ToRange(text, new Span(1000, 5));

        Assert.Equal(0, range.Start.Line);
        Assert.Equal(text.Length, range.Start.Character);
        Assert.Equal(0, range.End.Line);
        Assert.Equal(text.Length, range.End.Character);
    }

    [Fact]
    public void ToRange_never_throws_on_an_empty_document()
    {
        var range = DiagnosticsPublisher.ToRange(string.Empty, new Span(5, 3));

        Assert.Equal(0, range.Start.Line);
        Assert.Equal(0, range.Start.Character);
        Assert.Equal(0, range.End.Line);
        Assert.Equal(0, range.End.Character);
    }
}
