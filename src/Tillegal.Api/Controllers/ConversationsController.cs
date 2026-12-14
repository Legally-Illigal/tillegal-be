using MapsterMapper;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Tillegal.Api.Contracts.AiEvaluations;
using Tillegal.Api.Contracts.Attachments;
using Tillegal.Api.Contracts.Conversations;
using Tillegal.Api.Contracts.Messages;
using Tillegal.Application.Features.AiEvaluations.Commands.CreateMessageEvaluation;
using Tillegal.Application.Features.AiEvaluations.Commands.DeleteMessageEvaluation;
using Tillegal.Application.Features.AiEvaluations.Commands.UpdateMessageEvaluation;
using Tillegal.Application.Features.AiEvaluations.Queries.GetMessageEvaluation;
using Tillegal.Application.Features.Attachments.Commands.DeleteAttachment;
using Tillegal.Application.Features.Attachments.Commands.UploadAttachment;
using Tillegal.Application.Features.Attachments.Queries.DownloadAttachment;
using Tillegal.Application.Features.Attachments.Queries.GetAttachmentById;
using Tillegal.Application.Features.Attachments.Queries.GetAttachmentsByConversationId;
using Tillegal.Application.Features.Conversations.Commands.CreateConversation;
using Tillegal.Application.Features.Conversations.Commands.DeleteConversation;
using Tillegal.Application.Features.Conversations.Commands.UpdateConversation;
using Tillegal.Application.Features.Conversations.Queries.GetConversationById;
using Tillegal.Application.Features.Conversations.Queries.GetConversations;
using Tillegal.Application.Features.Messages.Commands.CreateMessage;
using Tillegal.Application.Features.Messages.Commands.StreamMessage;
using Tillegal.Application.Features.Messages.Commands.UpdateMessage;
using Tillegal.Application.Features.Messages.Queries.GetConversationMessages;
using Tillegal.Application.Features.Messages.Queries.GetMessageById;

namespace Tillegal.Api.Controllers;

[Authorize]
public sealed class ConversationsController(ISender mediator, IMapper mapper)
    : BaseApiController(mediator, mapper)
{
    [HttpPost]
    [ProducesResponseType(typeof(ConversationApiResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Create(
        [FromBody] CreateConversationApiRequest? request,
        CancellationToken cancellationToken)
    {
        var command = request is not null
            ? Mapper.Map<CreateConversationCommand>(request)
            : new CreateConversationCommand();

        var result = await Mediator.Send(command, cancellationToken);
        var response = Mapper.Map<ConversationApiResponse>(result);

        return CreatedAtAction(nameof(GetById), new { id = response.Id }, response);
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<ConversationApiResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAll(CancellationToken cancellationToken)
    {
        var result = await Mediator.Send(new GetConversationsQuery(), cancellationToken);
        var response = Mapper.Map<IReadOnlyList<ConversationApiResponse>>(result);

        return Ok(response);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ConversationApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(
        [FromRoute] Guid id,
        CancellationToken cancellationToken)
    {
        var result = await Mediator.Send(new GetConversationByIdQuery(id), cancellationToken);
        var response = Mapper.Map<ConversationApiResponse>(result);

        return Ok(response);
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(ConversationApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(
        [FromRoute] Guid id,
        [FromBody] UpdateConversationApiRequest request,
        CancellationToken cancellationToken)
    {
        var command = new UpdateConversationCommand(id, request.Title);
        var result = await Mediator.Send(command, cancellationToken);
        var response = Mapper.Map<ConversationApiResponse>(result);

        return Ok(response);
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(
        [FromRoute] Guid id,
        CancellationToken cancellationToken)
    {
        await Mediator.Send(new DeleteConversationCommand(id), cancellationToken);
        return NoContent();
    }

    [HttpPost("{conversationId:guid}/messages")]
    [ProducesResponseType(typeof(MessageApiResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateMessage(
        [FromRoute] Guid conversationId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateMessageApiRequest? request,
        CancellationToken cancellationToken)
    {
        var isRetry = IsRetryRequest(request);
        var role = string.IsNullOrWhiteSpace(request?.Role) ? "user" : request.Role;
        var command = new CreateMessageCommand(
            conversationId,
            role,
            request?.Content ?? string.Empty,
            request?.ParentMessageId,
            request?.Citations,
            isRetry);

        var result = await Mediator.Send(command, cancellationToken);
        var response = Mapper.Map<MessageApiResponse>(result);

        return CreatedAtAction(
            nameof(GetMessageById),
            new { conversationId, messageId = response.Id },
            response);
    }

    [HttpPost("{conversationId:guid}/messages/stream")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> StreamMessage(
        [FromRoute] Guid conversationId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateMessageApiRequest? request,
        CancellationToken cancellationToken)
    {
        var isRetry = IsRetryRequest(request);
        var role = string.IsNullOrWhiteSpace(request?.Role) ? "user" : request.Role;
        var command = new StreamMessageCommand(
            conversationId,
            role,
            request?.Content ?? string.Empty,
            request?.ParentMessageId,
            request?.Citations,
            isRetry);

        // Validation, authorization and ownership checks run eagerly here so that
        // failures surface as normal ProblemDetails responses before the SSE stream starts.
        var events = await Mediator.Send(command, cancellationToken);

        HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()
            ?.DisableBuffering();

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream";

        try
        {
            await foreach (var sseEvent in events.WithCancellation(cancellationToken))
            {
                var payload = sseEvent.Data?.RootElement.GetRawText() ?? "null";
                await Response.WriteAsync(
                    $"event: {sseEvent.EventType}\ndata: {payload}\n\n",
                    System.Text.Encoding.UTF8,
                    cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);

                sseEvent.Data?.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or request aborted; rethrow so the middleware
            // treats the connection as aborted rather than completing the response.
            throw;
        }

        return new EmptyResult();
    }

    [HttpGet("{conversationId:guid}/messages")]
    [ProducesResponseType(typeof(CursorPagedMessagesApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMessages(
        [FromRoute] Guid conversationId,
        [FromQuery] Guid? cursor,
        [FromQuery] int? limit,
        [FromQuery] int? pageSize,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = limit ?? pageSize ?? 5;
        var query = new GetConversationMessagesQuery(conversationId, cursor, effectiveLimit);
        var result = await Mediator.Send(query, cancellationToken);
        var response = Mapper.Map<CursorPagedMessagesApiResponse>(result);

        return Ok(response);
    }

    [HttpGet("{conversationId:guid}/messages/{messageId:guid}")]
    [ProducesResponseType(typeof(MessageApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMessageById(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid messageId,
        CancellationToken cancellationToken)
    {
        var query = new GetMessageByIdQuery(conversationId, messageId);
        var result = await Mediator.Send(query, cancellationToken);
        var response = Mapper.Map<MessageApiResponse>(result);

        return Ok(response);
    }

    [HttpPut("{conversationId:guid}/messages/{messageId:guid}")]
    [ProducesResponseType(typeof(MessageApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateMessage(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid messageId,
        [FromBody] UpdateMessageApiRequest request,
        CancellationToken cancellationToken)
    {
        var command = new UpdateMessageCommand(
            conversationId,
            messageId,
            request.Content,
            request.Citations);

        var result = await Mediator.Send(command, cancellationToken);
        var response = Mapper.Map<MessageApiResponse>(result);

        return Ok(response);
    }

    [HttpPost("{conversationId:guid}/messages/{messageId:guid}/evaluation")]
    [ProducesResponseType(typeof(AiEvaluationApiResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateMessageEvaluation(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid messageId,
        [FromBody] CreateAiEvaluationApiRequest request,
        CancellationToken cancellationToken)
    {
        var command = new CreateMessageEvaluationCommand(
            conversationId,
            messageId,
            request.IsHelpful,
            request.Rating,
            request.FeedbackComment);

        var result = await Mediator.Send(command, cancellationToken);
        var response = Mapper.Map<AiEvaluationApiResponse>(result);

        return CreatedAtAction(
            nameof(GetMessageEvaluation),
            new { conversationId, messageId },
            response);
    }

    [HttpGet("{conversationId:guid}/messages/{messageId:guid}/evaluation")]
    [ProducesResponseType(typeof(AiEvaluationApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMessageEvaluation(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid messageId,
        CancellationToken cancellationToken)
    {
        var query = new GetMessageEvaluationQuery(conversationId, messageId);
        var result = await Mediator.Send(query, cancellationToken);
        var response = Mapper.Map<AiEvaluationApiResponse>(result);

        return Ok(response);
    }

    [HttpPut("{conversationId:guid}/messages/{messageId:guid}/evaluation")]
    [ProducesResponseType(typeof(AiEvaluationApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateMessageEvaluation(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid messageId,
        [FromBody] UpdateAiEvaluationApiRequest request,
        CancellationToken cancellationToken)
    {
        var command = new UpdateMessageEvaluationCommand(
            conversationId,
            messageId,
            request.IsHelpful,
            request.Rating,
            request.FeedbackComment);

        var result = await Mediator.Send(command, cancellationToken);
        var response = Mapper.Map<AiEvaluationApiResponse>(result);

        return Ok(response);
    }

    [HttpDelete("{conversationId:guid}/messages/{messageId:guid}/evaluation")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteMessageEvaluation(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid messageId,
        CancellationToken cancellationToken)
    {
        var command = new DeleteMessageEvaluationCommand(conversationId, messageId);
        await Mediator.Send(command, cancellationToken);

        return NoContent();
    }

    [HttpPost("{conversationId:guid}/attachments")]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(AttachmentApiResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UploadAttachment(
        [FromRoute] Guid conversationId,
        IFormFile file,
        CancellationToken cancellationToken)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Invalid file",
                Detail = "A non-empty file must be provided.",
                Status = StatusCodes.Status400BadRequest
            });
        }

        using var stream = file.OpenReadStream();
        var command = new UploadAttachmentCommand(
            conversationId,
            file.FileName,
            file.ContentType,
            file.Length,
            stream);

        var result = await Mediator.Send(command, cancellationToken);
        var response = Mapper.Map<AttachmentApiResponse>(result);

        return CreatedAtAction(
            nameof(GetAttachmentById),
            new { conversationId = response.ConversationId, attachmentId = response.Id },
            response);
    }

    [HttpGet("{conversationId:guid}/attachments")]
    [ProducesResponseType(typeof(IReadOnlyList<AttachmentApiResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAttachments(
        [FromRoute] Guid conversationId,
        CancellationToken cancellationToken)
    {
        var result = await Mediator.Send(new GetAttachmentsByConversationIdQuery(conversationId), cancellationToken);
        var response = Mapper.Map<IReadOnlyList<AttachmentApiResponse>>(result);

        return Ok(response);
    }

    [HttpGet("{conversationId:guid}/attachments/{attachmentId:guid}")]
    [ProducesResponseType(typeof(AttachmentApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAttachmentById(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid attachmentId,
        CancellationToken cancellationToken)
    {
        var result = await Mediator.Send(new GetAttachmentByIdQuery(conversationId, attachmentId), cancellationToken);
        var response = Mapper.Map<AttachmentApiResponse>(result);

        return Ok(response);
    }

    [HttpGet("{conversationId:guid}/attachments/{attachmentId:guid}/download")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadAttachment(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid attachmentId,
        CancellationToken cancellationToken)
    {
        var result = await Mediator.Send(new DownloadAttachmentQuery(conversationId, attachmentId), cancellationToken);

        return File(result.Content, result.ContentType, result.FileName);
    }

    [HttpDelete("{conversationId:guid}/attachments/{attachmentId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteAttachment(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid attachmentId,
        CancellationToken cancellationToken)
    {
        await Mediator.Send(new DeleteAttachmentCommand(conversationId, attachmentId), cancellationToken);

        return NoContent();
    }

    private static bool IsRetryRequest(CreateMessageApiRequest? request)
        => request is null
        || request.Content is null
        || (string.IsNullOrWhiteSpace(request.Content) && request.ParentMessageId.HasValue);
}
