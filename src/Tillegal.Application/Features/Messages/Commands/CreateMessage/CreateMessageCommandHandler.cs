using MapsterMapper;
using MediatR;
using Tillegal.Application.Common.Exceptions;
using Tillegal.Application.Common.Interfaces;
using Tillegal.Application.Common.Models;
using Tillegal.Application.Features.Messages.Models;
using Tillegal.Domain.Interfaces.Services;

namespace Tillegal.Application.Features.Messages.Commands.CreateMessage;

public sealed class CreateMessageCommandHandler(
    ICurrentUserService currentUserService,
    IConversationService conversationService,
    IConversationMessageService messageService,
    IAiServiceClient aiServiceClient,
    IUnitOfWork unitOfWork,
    IMapper mapper) : IRequestHandler<CreateMessageCommand, MessageDto>
{
    public async Task<MessageDto> Handle(
        CreateMessageCommand request,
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

            return mapper.Map<MessageDto>(singleMessage);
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

        var aiResult = await aiServiceClient.ConsultLegalAsync(
            userMessage.Content,
            workflowMode,
            history,
            cancellationToken);

        var assistantMessage = await messageService.CreateMessageAsync(
            request.ConversationId,
            "assistant",
            aiResult.Content,
            userMessage.Id,
            aiResult.Citations,
            cancellationToken);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return mapper.Map<MessageDto>(assistantMessage);
    }
}
