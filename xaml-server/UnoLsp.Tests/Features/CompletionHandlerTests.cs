using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using UnoLsp.Parsing;
using UnoLsp.Server;

namespace UnoLsp.Tests.Features;

/// <summary>
/// The position-to-offset conversion the completion handler needs - the inverse of
/// <see cref="DiagnosticsPublisher.ToRange"/>, which every later position-taking handler (hover,
/// definition) will want too, so it is pinned down here rather than left implicit.
/// </summary>
public class CompletionHandlerTests
{
    [Fact]
    public void ToOffset_finds_the_offset_of_a_position_on_a_later_line()
    {
        const string text = "line one\nline two\nline three";
        int expected = text.IndexOf("two", StringComparison.Ordinal);

        Assert.Equal(expected, CompletionHandler.ToOffset(text, new Position(1, 5)));
        Assert.Equal(0, CompletionHandler.ToOffset(text, new Position(0, 0)));
    }

    [Fact]
    public void ToOffset_round_trips_with_ToRange_for_every_offset()
    {
        const string text = "<Page>\n  <TextBlock Text=\"a\" />\n</Page>\n";

        for (int offset = 0; offset <= text.Length; offset++)
        {
            var range = DiagnosticsPublisher.ToRange(text, new Span(offset, 0));

            Assert.Equal(offset, CompletionHandler.ToOffset(text, range.Start));
        }
    }

    [Fact]
    public void ToOffset_clamps_a_character_past_the_end_of_its_line()
    {
        const string text = "ab\ncd";

        Assert.Equal(2, CompletionHandler.ToOffset(text, new Position(0, 99)));
        Assert.Equal(5, CompletionHandler.ToOffset(text, new Position(1, 99)));
    }

    [Fact]
    public void ToOffset_clamps_a_line_past_the_end_of_the_document()
    {
        const string text = "ab\ncd";

        Assert.Equal(text.Length, CompletionHandler.ToOffset(text, new Position(9, 0)));
        Assert.Equal(0, CompletionHandler.ToOffset(string.Empty, new Position(3, 4)));
    }
}
