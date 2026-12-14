using System.Text.Json;
using FluentValidation;

namespace Tillegal.Application.Features.Messages.Commands.StreamMessage;

public sealed class StreamMessageCommandValidator : AbstractValidator<StreamMessageCommand>
{
    public StreamMessageCommandValidator()
    {
        RuleFor(x => x.ConversationId)
            .NotEmpty()
            .WithMessage("ConversationId cannot be empty.");

        RuleFor(x => x.Role)
            .NotEmpty()
            .WithMessage("Role cannot be empty.")
            .Must(role => role is not null && role.Trim().ToLowerInvariant() is "user" or "assistant" or "system")
            .WithMessage("Role must be 'user', 'assistant', or 'system'.")
            .When(x => !x.IsRetry);

        RuleFor(x => x.Content)
            .NotEmpty()
            .WithMessage("Content cannot be empty.")
            .When(x => !x.IsRetry);

        RuleFor(x => x.ParentMessageId)
            .Must(id => !id.HasValue || id.Value != Guid.Empty)
            .WithMessage("ParentMessageId cannot be an empty GUID when specified.");
    }
}
