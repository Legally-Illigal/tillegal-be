using System.Runtime.CompilerServices;
using System.Text.Json;
using Tillegal.Application.Common.Models;

namespace Tillegal.Application.Common.Streaming;

/// <summary>
/// Parses a raw Server-Sent Events (SSE) text stream into <see cref="AiStreamEvent"/> instances.
/// Handles CRLF line endings, data split across multiple <c>data:</c> lines (joined with \n),
/// and events without a trailing blank line at the end of the stream.
/// </summary>
public static class SseStreamParser
{
    private const string EventFieldPrefix = "event:";
    private const string DataFieldPrefix = "data:";
    private const string CommentFieldPrefix = ":";

    public static async IAsyncEnumerable<AiStreamEvent> ParseAsync(
        TextReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string? eventType = null;
        List<string> dataLines = new();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                var completedEvent = TryBuildEvent(eventType, dataLines);
                if (completedEvent is not null)
                {
                    yield return completedEvent;
                }

                eventType = null;
                dataLines.Clear();
                continue;
            }

            if (line.StartsWith(CommentFieldPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith(EventFieldPrefix, StringComparison.Ordinal))
            {
                eventType = line[EventFieldPrefix.Length..].Trim();
            }
            else if (line.StartsWith(DataFieldPrefix, StringComparison.Ordinal))
            {
                // Per the SSE spec, a single leading space after the colon is removed.
                var data = line[DataFieldPrefix.Length..];
                if (data.StartsWith(' '))
                {
                    data = data[1..];
                }

                dataLines.Add(data);
            }

            // Other SSE fields (id:, retry:) are intentionally ignored.
        }

        var finalEvent = TryBuildEvent(eventType, dataLines);
        if (finalEvent is not null)
        {
            yield return finalEvent;
        }
    }

    private static AiStreamEvent? TryBuildEvent(string? eventType, List<string> dataLines)
    {
        if (dataLines.Count == 0)
        {
            return null;
        }

        var payload = string.Join("\n", dataLines);
        JsonDocument? data;
        try
        {
            data = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            // Non-JSON payloads are relayed with a null data payload rather than
            // tearing down the whole stream.
            data = null;
        }

        return new AiStreamEvent(eventType ?? "message", data);
    }
}
