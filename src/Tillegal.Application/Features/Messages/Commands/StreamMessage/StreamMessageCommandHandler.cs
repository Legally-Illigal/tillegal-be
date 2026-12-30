using System.Diagnostics;
using System.Text.Json;
using MediatR;
using Microsoft.Extensions.Logging;
using Tillegal.Application.Common.Exceptions;
using Tillegal.Application.Common.Interfaces;
using Tillegal.Application.Common.Models;
using Tillegal.Domain.Interfaces.Services;

namespace Tillegal.Application.Features.Messages.Commands.StreamMessage;

public sealed class StreamMessageCommandHandler(
    ICurrentUserService currentUserService,
    IConversationService conversationService,
    IConversationMessageService messageService,
    IAiServiceClient aiServiceClient,
    IUnitOfWork unitOfWork,
    ILogger<StreamMessageCommandHandler> logger) : IRequestHandler<
        StreamMessageCommand,
        IAsyncEnumerable<StreamMessageEvent>>
{
    public async Task<IAsyncEnumerable<StreamMessageEvent>> Handle(
        StreamMessageCommand request,
        CancellationToken cancellationToken)
    {
        await MessageConsultationHelper.ValidateConversationAccessAsync(
            currentUserService,
            conversationService,
            request.ConversationId,
            cancellationToken);

        var isUserMessage = request.IsRetry || string.Equals(request.Role, "user", StringComparison.OrdinalIgnoreCase);
        if (!isUserMessage)
        {
            await MessageConsultationHelper.ValidateParentMessageAsync(
                messageService,
                request.ConversationId,
                request.ParentMessageId,
                cancellationToken);

            var singleMessage = await messageService.CreateMessageAsync(
                request.ConversationId,
                request.Role,
                request.Content,
                request.ParentMessageId,
                request.Citations,
                cancellationToken);

            await unitOfWork.SaveChangesAsync(cancellationToken);

            return NonUserMessageStreamAsync(request.ConversationId, singleMessage.Id, singleMessage.Content);
        }

        var (userMessage, history) = await MessageConsultationHelper.ResolveUserMessageAndHistoryAsync(
            messageService,
            unitOfWork,
            request.ConversationId,
            request.Role,
            request.Content,
            request.ParentMessageId,
            request.Citations,
            request.IsRetry,
            cancellationToken);

        var workflowMode = MessageConsultationHelper.GetWorkflowMode(currentUserService.Role);

        return new StreamingConsultationEnumerator(
            aiServiceClient,
            messageService,
            unitOfWork,
            logger,
            request.ConversationId,
            userMessage,
            userMessage.Content,
            workflowMode,
            history,
            cancellationToken);
    }

    private static async IAsyncEnumerable<StreamMessageEvent> NonUserMessageStreamAsync(
        Guid conversationId,
        Guid messageId,
        string content)
    {
        await Task.CompletedTask;
        yield return new StreamMessageEvent(
            "done",
            JsonSerializer.SerializeToDocument(new
            {
                content,
                assistantMessageId = messageId,
                conversationId
            }));
    }

    /// <summary>
    /// Relays AI service events one by one while the stream is healthy. On the
    /// <c>done</c> event, the user message and assistant message are persisted
    /// (single <see cref="IUnitOfWork.SaveChangesAsync"/>), and an enriched
    /// <c>done</c> event containing "assistantMessageId" and "conversationId" is
    /// yielded. If an <c>error</c> event or exception occurs before that point,
    /// an error event is yielded and nothing is persisted.
    /// </summary>
    private sealed class StreamingConsultationEnumerator(
        IAiServiceClient aiServiceClient,
        IConversationMessageService messageService,
        IUnitOfWork unitOfWork,
        ILogger<StreamMessageCommandHandler> logger,
        Guid conversationId,
        Domain.Entities.ConversationMessage userMessage,
        string prompt,
        string workflowMode,
        IReadOnlyList<ConversationHistoryItem> history,
        CancellationToken cancellationToken) : IAsyncEnumerator<StreamMessageEvent>, IAsyncEnumerable<StreamMessageEvent>
    {
        private const string CitationsEventType = "citations";
        private const string DoneEventType = "done";
        private const string ErrorEventType = "error";

        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

        private IAsyncEnumerator<AiStreamEvent>? _source;
        private JsonElement? _citations;
        private StreamMessageEvent? _current;
        private bool _finished;

        public StreamMessageEvent Current => _current!;

        public IAsyncEnumerator<StreamMessageEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => this;

        public async ValueTask<bool> MoveNextAsync()
        {
            if (_finished)
            {
                return false;
            }

            if (_source is null)
            {
                logger.LogInformation(
                    "AI consultation stream starting for conversation {ConversationId}, user message {UserMessageId}, workflow mode {WorkflowMode}, history turns {HistoryCount}, prompt length {PromptLength}",
                    conversationId,
                    userMessage.Id,
                    workflowMode,
                    history.Count,
                    prompt.Length);
                _source = aiServiceClient
                    .ConsultLegalStreamAsync(prompt, workflowMode, history, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
            }

            try
            {
                if (!await _source.MoveNextAsync())
                {
                    // The stream ended without a done event; nothing is persisted.
                    logger.LogWarning(
                        "AI consultation stream ended without a done event after {ElapsedMilliseconds} ms for conversation {ConversationId}",
                        _stopwatch.ElapsedMilliseconds,
                        conversationId);
                    return Complete(BuildErrorEvent(
                        new InvalidOperationException("AI service stream ended without a done event.")));
                }

                var aiEvent = _source.Current;
                if (string.Equals(aiEvent.EventType, DoneEventType, StringComparison.OrdinalIgnoreCase))
                {
                    return Complete(await PersistAndBuildFinalEventAsync(aiEvent.Data));
                }

                if (string.Equals(aiEvent.EventType, ErrorEventType, StringComparison.OrdinalIgnoreCase))
                {
                    // Error reported by the AI service before anything is persisted.
                    logger.LogWarning(
                        "AI consultation stream reported an error event after {ElapsedMilliseconds} ms for conversation {ConversationId}: {Payload}",
                        _stopwatch.ElapsedMilliseconds,
                        conversationId,
                        aiEvent.Data?.RootElement.ToString());
                    return Complete(new StreamMessageEvent(aiEvent.EventType, aiEvent.Data));
                }

                if (string.Equals(aiEvent.EventType, CitationsEventType, StringComparison.OrdinalIgnoreCase))
                {
                    // The AI payload is relayed unchanged; only a detached copy of the
                    // citations element is kept for persisting the assistant message.
                    if (aiEvent.Data is not null)
                    {
                        _citations = aiEvent.Data.RootElement.Clone();
                    }
                }

                LogRelayedEvent(aiEvent);
                return ContinueWith(new StreamMessageEvent(aiEvent.EventType, aiEvent.Data));
            }
            catch (OperationCanceledException)
            {
                _finished = true;
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "AI consultation stream failed after {ElapsedMilliseconds} ms for conversation {ConversationId}",
                    _stopwatch.ElapsedMilliseconds,
                    conversationId);
                return Complete(BuildErrorEvent(ex));
            }
        }

        private void LogRelayedEvent(AiStreamEvent aiEvent)
        {
            var stage = ExtractStage(aiEvent);
            if (string.Equals(aiEvent.EventType, "meta", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogDebug(
                    "AI consultation stream {EventType} after {ElapsedMilliseconds} ms for conversation {ConversationId}",
                    aiEvent.EventType,
                    _stopwatch.ElapsedMilliseconds,
                    conversationId);
                return;
            }

            logger.LogInformation(
                "AI consultation stream {EventType}{StageDetail} after {ElapsedMilliseconds} ms for conversation {ConversationId}",
                aiEvent.EventType,
                string.IsNullOrEmpty(stage) ? string.Empty : $" ({stage})",
                _stopwatch.ElapsedMilliseconds,
                conversationId);
        }

        private static string? ExtractStage(AiStreamEvent aiEvent)
        {
            if (aiEvent.Data is not null
                && aiEvent.Data.RootElement.ValueKind == JsonValueKind.Object
                && aiEvent.Data.RootElement.TryGetProperty("stage", out var stageElement)
                && stageElement.ValueKind == JsonValueKind.String)
            {
                return stageElement.GetString();
            }

            return null;
        }

        private bool Complete(StreamMessageEvent streamEvent)
        {
            _finished = true;
            _current = streamEvent;
            return true;
        }

        private bool ContinueWith(StreamMessageEvent streamEvent)
        {
            _current = streamEvent;
            return true;
        }

        private async Task<StreamMessageEvent> PersistAndBuildFinalEventAsync(JsonDocument? doneData)
        {
            var content = ExtractContent(doneData);
            var persistStopwatch = Stopwatch.StartNew();

            var assistantMessage = await messageService.CreateMessageAsync(
                conversationId,
                "assistant",
                content,
                userMessage.Id,
                PersistedCitations(_citations),
                cancellationToken);

            await unitOfWork.SaveChangesAsync(cancellationToken);
            persistStopwatch.Stop();

            logger.LogInformation(
                "AI consultation stream completed after {TotalElapsedMilliseconds} ms (assistant message persisted in {PersistElapsedMilliseconds} ms) for conversation {ConversationId}, assistant message {AssistantMessageId}",
                _stopwatch.ElapsedMilliseconds,
                persistStopwatch.ElapsedMilliseconds,
                conversationId,
                assistantMessage.Id);

            return new StreamMessageEvent(
                DoneEventType,
                WithStreamMetadata(doneData, assistantMessage.Id, conversationId));
        }

        // AI streams {"citations": [...]} as the event data; persist the bare array
        // so API consumers read message citations directly instead of the wrapper.
        private static JsonDocument? PersistedCitations(JsonElement? citations)
        {
            if (citations is not { } element)
            {
                return null;
            }

            if (
                element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("citations", out var inner)
                && inner.ValueKind == JsonValueKind.Array
            )
            {
                return JsonDocument.Parse(inner.GetRawText());
            }

            return JsonDocument.Parse(element.GetRawText());
        }

        private static string ExtractContent(JsonDocument? doneData)
        {
            if (doneData is null)
            {
                return string.Empty;
            }

            return doneData.RootElement.TryGetProperty("content", out var contentElement)
                && contentElement.ValueKind == JsonValueKind.String
                    ? contentElement.GetString() ?? string.Empty
                    : string.Empty;
        }

        private static StreamMessageEvent BuildErrorEvent(Exception exception)
        {
            var data = JsonSerializer.SerializeToDocument(new
            {
                schema_version = "consultation-error-v1",
                request_id = (string?)null,
                error = new
                {
                    code = "ai_service_unavailable",
                    message = exception.Message,
                    retryable = true
                }
            });

            return new StreamMessageEvent(ErrorEventType, data);
        }

        private static JsonDocument WithStreamMetadata(JsonDocument? doneData, Guid assistantMessageId, Guid conversationId)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                if (doneData is not null)
                {
                    foreach (var property in doneData.RootElement.EnumerateObject())
                    {
                        property.WriteTo(writer);
                    }
                }

                writer.WriteString("assistantMessageId", assistantMessageId);
                writer.WriteString("conversationId", conversationId);
                writer.WriteEndObject();
            }

            return JsonDocument.Parse(buffer.ToArray());
        }

        public async ValueTask DisposeAsync()
        {
            if (_source is not null)
            {
                await _source.DisposeAsync();
            }
        }
    }
}
