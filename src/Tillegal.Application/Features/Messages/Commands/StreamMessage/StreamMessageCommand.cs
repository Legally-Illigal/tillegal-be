using System.Text.Json;
using MediatR;

namespace Tillegal.Application.Features.Messages.Commands.StreamMessage;

public sealed record StreamMessageCommand(
    Guid ConversationId,
    string Role,
    string Content,
    Guid? ParentMessageId = null,
    JsonDocument? Citations = null,
    bool IsRetry = false)
    : IRequest<IAsyncEnumerable<StreamMessageEvent>>;
