using System.Text.Json;

namespace Tillegal.Application.Common.Models;

/// <summary>
/// A single Server-Sent Event received from the AI service stream.
/// <paramref name="Data"/> holds the raw JSON payload of the event, relayed unchanged.
/// </summary>
public sealed record AiStreamEvent(string EventType, JsonDocument? Data);
