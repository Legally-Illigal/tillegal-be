using System.Text.Json;
using MediatR;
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
    IUnitOfWork unitOfWork) : IRequestHandler<
        StreamMessageCommand,
        IAsyncEnumerable<StreamMessageEvent>>
{
    public async Task<IAsyncEnumerable<StreamMessageEvent>> Handle(
        StreamMessageCommand request,
        CancellationToken cancellationToken)
    {
        var userId = currentUserService.UserId
            ?? throw new UnauthorizedException("User is not authenticated.");

        var isAdmin = string.Equals(currentUserService.Role, "Admin", StringComparison.OrdinalIgnoreCase);
        if (isAdmin)
        {
            throw new ForbiddenAccessException("Admin is not allowed to send messages.");
        }

        var conversation = await conversationService.GetConversationByIdAsync(
            request.ConversationId,
            cancellationToken);

        if (conversation is null)
        {
            throw new NotFoundException("Conversation", request.ConversationId);
        }

        if (conversation.UserId != userId)
        {
            throw new ForbiddenAccessException("You do not have access to this conversation.");
        }

        if (request.ParentMessageId.HasValue && request.ParentMessageId.Value != Guid.Empty)
        {
            var parentMessage = await messageService.GetMessageByIdAsync(
                request.ParentMessageId.Value,
                cancellationToken);

            if (parentMessage is null || parentMessage.ConversationId != request.ConversationId)
            {
                throw new NotFoundException("Message", request.ParentMessageId.Value);
            }
        }

        var isUserMessage = string.Equals(request.Role, "user", StringComparison.OrdinalIgnoreCase);
        if (!isUserMessage)
        {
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

        // The user message is created in memory only; it is persisted together with
        // the assistant message once the AI stream completes successfully.
        var userMessage = await messageService.CreateMessageAsync(
            request.ConversationId,
            request.Role,
            request.Content,
            request.ParentMessageId,
            request.Citations,
            cancellationToken);

        var isLawyer = string.Equals(currentUserService.Role, "Lawyer", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(currentUserService.Role, "Lawer", StringComparison.OrdinalIgnoreCase);
        var workflowMode = isLawyer ? "multi_agent" : "single_agent";

        var previousMessages = await messageService.GetMessagesByConversationIdAsync(
            request.ConversationId,
            cancellationToken);

        var history = previousMessages
            .TakeLast(10)
            .Select(m => new ConversationHistoryItem(m.Role, m.Content))
            .ToList();

        return new StreamingConsultationEnumerator(
            aiServiceClient,
            messageService,
            unitOfWork,
            request.ConversationId,
            userMessage,
            request.Content,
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
                _source = aiServiceClient
                    .ConsultLegalStreamAsync(prompt, workflowMode, history, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
            }

            try
            {
                if (!await _source.MoveNextAsync())
                {
                    // The stream ended without a done event; nothing is persisted.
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

                return ContinueWith(new StreamMessageEvent(aiEvent.EventType, aiEvent.Data));
            }
            catch (OperationCanceledException)
            {
                _finished = true;
                throw;
            }
            catch (Exception ex)
            {
                return Complete(BuildErrorEvent(ex));
            }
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

            var assistantMessage = await messageService.CreateMessageAsync(
                conversationId,
                "assistant",
                content,
                userMessage.Id,
                _citations is { } citationsElement
                    ? JsonDocument.Parse(citationsElement.GetRawText())
                    : null,
                cancellationToken);

            await unitOfWork.SaveChangesAsync(cancellationToken);

            return new StreamMessageEvent(
                DoneEventType,
                WithStreamMetadata(doneData, assistantMessage.Id, conversationId));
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
