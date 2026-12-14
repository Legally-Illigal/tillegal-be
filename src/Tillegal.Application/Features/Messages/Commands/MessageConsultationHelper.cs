using System.Text.Json;
using Tillegal.Application.Common.Exceptions;
using Tillegal.Application.Common.Interfaces;
using Tillegal.Application.Common.Models;
using Tillegal.Domain.Entities;
using Tillegal.Domain.Interfaces.Services;

namespace Tillegal.Application.Features.Messages.Commands;

internal static class MessageConsultationHelper
{
    public static async Task ValidateConversationAccessAsync(
        ICurrentUserService currentUserService,
        IConversationService conversationService,
        Guid conversationId,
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
            conversationId,
            cancellationToken);

        if (conversation is null)
        {
            throw new NotFoundException("Conversation", conversationId);
        }

        if (conversation.UserId != userId)
        {
            throw new ForbiddenAccessException("You do not have access to this conversation.");
        }
    }

    public static async Task ValidateParentMessageAsync(
        IConversationMessageService messageService,
        Guid conversationId,
        Guid? parentMessageId,
        CancellationToken cancellationToken)
    {
        if (!parentMessageId.HasValue || parentMessageId.Value == Guid.Empty)
        {
            return;
        }

        var parentMessage = await messageService.GetMessageByIdAsync(
            parentMessageId.Value,
            cancellationToken);

        if (parentMessage is null || parentMessage.ConversationId != conversationId)
        {
            throw new NotFoundException("Message", parentMessageId.Value);
        }
    }

    /// <summary>
    /// Resolves the target user message and prior conversation history.
    /// On a new message, the user message is persisted immediately so that it
    /// survives AI failures and can be retried later. On retry, the existing
    /// user message is reused without creating a duplicate.
    /// </summary>
    public static async Task<(ConversationMessage UserMessage, IReadOnlyList<ConversationHistoryItem> History)> ResolveUserMessageAndHistoryAsync(
        IConversationMessageService messageService,
        IUnitOfWork unitOfWork,
        Guid conversationId,
        string role,
        string content,
        Guid? parentMessageId,
        JsonDocument? citations,
        bool isRetry,
        CancellationToken cancellationToken)
    {
        if (isRetry)
        {
            var allMessages = await messageService.GetMessagesByConversationIdAsync(
                conversationId,
                cancellationToken);

            var existingUserMessage = parentMessageId.HasValue && parentMessageId.Value != Guid.Empty
                ? allMessages.FirstOrDefault(m =>
                    m.Id == parentMessageId.Value &&
                    string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))
                    ?? throw new NotFoundException("Message", parentMessageId.Value)
                : allMessages.LastOrDefault(m =>
                    string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))
                    ?? throw new NotFoundException($"No user message found to retry in conversation '{conversationId}'.");

            var priorHistory = allMessages
                .TakeWhile(m => m.Id != existingUserMessage.Id)
                .TakeLast(10)
                .Select(m => new ConversationHistoryItem(m.Role, m.Content))
                .ToList();

            return (existingUserMessage, priorHistory);
        }

        await ValidateParentMessageAsync(messageService, conversationId, parentMessageId, cancellationToken);

        var previousMessages = await messageService.GetMessagesByConversationIdAsync(
            conversationId,
            cancellationToken);

        var history = previousMessages
            .TakeLast(10)
            .Select(m => new ConversationHistoryItem(m.Role, m.Content))
            .ToList();

        var userMessage = await messageService.CreateMessageAsync(
            conversationId,
            role,
            content,
            parentMessageId,
            citations,
            cancellationToken);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return (userMessage, history);
    }

    public static string GetWorkflowMode(string? role)
    {
        var isLawyer = string.Equals(role, "Lawyer", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(role, "Lawer", StringComparison.OrdinalIgnoreCase);
        return isLawyer ? "multi_agent" : "single_agent";
    }
}
