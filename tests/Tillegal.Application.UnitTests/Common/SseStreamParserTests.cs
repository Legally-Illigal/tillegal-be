using System.Text;
using FluentAssertions;
using Tillegal.Application.Common.Streaming;
using Xunit;

namespace Tillegal.Application.UnitTests.Common;

public sealed class SseStreamParserTests
{
    private static async Task<List<(string EventType, string? RawData)>> ParseAsync(string input, bool crlf = false)
    {
        var payload = crlf ? input.Replace("\n", "\r\n") : input;
        using var reader = new StringReader(payload);

        var results = new List<(string, string?)>();
        await foreach (var sseEvent in SseStreamParser.ParseAsync(reader, CancellationToken.None))
        {
            results.Add((sseEvent.EventType, sseEvent.Data?.RootElement.GetRawText()));
        }

        return results;
    }

    [Fact]
    public async Task ParseAsync_WithSimpleEvents_ShouldYieldEventTypeAndData()
    {
        var input = """
            event: meta
            data: {"request_id":"r1"}

            event: status
            data: {"stage":"retrieve"}

            """;

        var events = await ParseAsync(input);

        events.Should().HaveCount(2);
        events[0].EventType.Should().Be("meta");
        events[0].RawData.Should().Be("""{"request_id":"r1"}""");
        events[1].EventType.Should().Be("status");
        events[1].RawData.Should().Be("""{"stage":"retrieve"}""");
    }

    [Fact]
    public async Task ParseAsync_WithCrlfLineEndings_ShouldYieldEvents()
    {
        var input = """
            event: meta
            data: {"request_id":"r1"}

            """;

        var events = await ParseAsync(input, crlf: true);

        events.Should().HaveCount(1);
        events[0].EventType.Should().Be("meta");
        events[0].RawData.Should().Be("""{"request_id":"r1"}""");
    }

    [Fact]
    public async Task ParseAsync_WithMultiLineData_ShouldJoinWithNewline()
    {
        // Data split across several data: lines is joined with \n — here a
        // pretty-printed JSON payload arrives as three data: lines.
        var input = """
            event: done
            data: {
            data: "content":"line1",
            data: "stage":"final"}

            """;

        var events = await ParseAsync(input);

        events.Should().HaveCount(1);
        events[0].EventType.Should().Be("done");
        events[0].RawData.Should().Be("{\n\"content\":\"line1\",\n\"stage\":\"final\"}");
    }

    [Fact]
    public async Task ParseAsync_WithoutTrailingBlankLine_ShouldYieldFinalEvent()
    {
        var input = "event: done\ndata: {\"content\":\"final\"}";

        var events = await ParseAsync(input);

        events.Should().HaveCount(1);
        events[0].EventType.Should().Be("done");
        events[0].RawData.Should().Be("""{"content":"final"}""");
    }

    [Fact]
    public async Task ParseAsync_WithCommentAndUnknownFields_ShouldIgnoreThem()
    {
        var input = """
            : keep-alive
            id: 42
            retry: 5000
            event: status
            data: {"stage":"verify"}

            """;

        var events = await ParseAsync(input);

        events.Should().HaveCount(1);
        events[0].EventType.Should().Be("status");
        events[0].RawData.Should().Be("""{"stage":"verify"}""");
    }

    [Fact]
    public async Task ParseAsync_WithNonJsonData_ShouldYieldEventWithNullData()
    {
        var input = """
            event: ping
            data: not-json

            """;

        var events = await ParseAsync(input);

        events.Should().HaveCount(1);
        events[0].EventType.Should().Be("ping");
        events[0].RawData.Should().BeNull();
    }
}
