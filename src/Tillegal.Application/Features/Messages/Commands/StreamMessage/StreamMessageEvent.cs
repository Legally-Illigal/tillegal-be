using System.Text.Json;

namespace Tillegal.Application.Features.Messages.Commands.StreamMessage;

/// <summary>
/// A single Server-Sent Event yielded by the streaming message consultation.
/// <paramref name="Data"/> holds the raw JSON payload; for the final <c>done</c>
/// event it additionally contains "assistantMessageId" and "conversationId".
/// </summary>
public sealed record StreamMessageEvent(string EventType, JsonDocument? Data);
