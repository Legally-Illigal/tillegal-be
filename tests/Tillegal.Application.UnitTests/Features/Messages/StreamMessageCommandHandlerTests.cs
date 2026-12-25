using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Tillegal.Application.Common.Exceptions;
using Tillegal.Application.Common.Interfaces;
using Tillegal.Application.Common.Models;
using Tillegal.Application.Features.Messages.Commands.StreamMessage;
using Tillegal.Domain.Entities;
using Tillegal.Domain.Interfaces.Services;
using Xunit;

namespace Tillegal.Application.UnitTests.Features.Messages;

public sealed class StreamMessageCommandHandlerTests
{
    private readonly ICurrentUserService _currentUserService = Substitute.For<ICurrentUserService>();
    private readonly IConversationService _conversationService = Substitute.For<IConversationService>();
    private readonly IConversationMessageService _messageService = Substitute.For<IConversationMessageService>();
    private readonly IAiServiceClient _aiServiceClient = Substitute.For<IAiServiceClient>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly StreamMessageCommandHandler _handler;

    public StreamMessageCommandHandlerTests()
    {
        _handler = new StreamMessageCommandHandler(
            _currentUserService,
            _conversationService,
            _messageService,
            _aiServiceClient,
            _unitOfWork,
            NullLogger<StreamMessageCommandHandler>.Instance);
    }

    private static async Task<List<StreamMessageEvent>> CollectAsync(IAsyncEnumerable<StreamMessageEvent> events)
    {
        var results = new List<StreamMessageEvent>();
        await foreach (var sseEvent in events)
        {
            results.Add(sseEvent);
        }

        return results;
    }

    private Guid SetupAuthenticatedUser(string role)
    {
        var userId = Guid.CreateVersion7();
        _currentUserService.UserId.Returns(userId);
        _currentUserService.Role.Returns(role);
        return userId;
    }

    private void SetupConversation(Guid userId, Guid conversationId)
    {
        _conversationService.GetConversationByIdAsync(conversationId, Arg.Any<CancellationToken>())
            .Returns(Conversation.Create(userId, "My Chat"));
        _messageService.GetMessagesByConversationIdAsync(conversationId, Arg.Any<CancellationToken>())
            .Returns(new List<ConversationMessage>());
    }

    [Fact]
    public async Task Handle_WhenUserIsAdmin_ShouldThrowForbiddenAccessException()
    {
        // Arrange
        SetupAuthenticatedUser("Admin");
        var command = new StreamMessageCommand(Guid.CreateVersion7(), "user", "Hello");

        // Act
        var act = () => _handler.Handle(command, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ForbiddenAccessException>()
            .WithMessage("Admin is not allowed to send messages.");
    }

    [Fact]
    public async Task Handle_WhenUserNotAuthenticated_ShouldThrowUnauthorizedException()
    {
        // Arrange
        _currentUserService.UserId.Returns((Guid?)null);
        var command = new StreamMessageCommand(Guid.CreateVersion7(), "user", "Hello");

        // Act
        var act = () => _handler.Handle(command, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<UnauthorizedException>();
    }

    [Fact]
    public async Task Handle_WhenUserDoesNotOwnConversation_ShouldThrowForbiddenAccessException()
    {
        // Arrange
        var userId = Guid.CreateVersion7();
        var otherUserId = Guid.CreateVersion7();
        var conversationId = Guid.CreateVersion7();
        SetupAuthenticatedUser("User");
        _conversationService.GetConversationByIdAsync(conversationId, Arg.Any<CancellationToken>())
            .Returns(Conversation.Create(otherUserId, "Other's Chat"));

        var command = new StreamMessageCommand(conversationId, "user", "Hello");

        // Act
        var act = () => _handler.Handle(command, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ForbiddenAccessException>();
    }

    [Fact]
    public async Task Handle_WhenConversationNotFound_ShouldThrowNotFoundException()
    {
        // Arrange
        SetupAuthenticatedUser("User");
        _conversationService.GetConversationByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((Conversation?)null);

        var command = new StreamMessageCommand(Guid.CreateVersion7(), "user", "Hello");

        // Act
        var act = () => _handler.Handle(command, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task Handle_WithUserRole_ShouldStreamEvents_PersistMessagesOnDone_AndEnrichFinalDoneEvent()
    {
        // Arrange
        var conversationId = Guid.CreateVersion7();
        var userId = SetupAuthenticatedUser("User");
        SetupConversation(userId, conversationId);

        var userMsg = ConversationMessage.CreateUserMessage(conversationId, "Hello legal AI");
        var assistantMsg = ConversationMessage.CreateAssistantMessage(conversationId, "Final answer", userMsg.Id);
        _messageService.CreateMessageAsync(conversationId, "user", "Hello legal AI", null, null, Arg.Any<CancellationToken>())
            .Returns(userMsg);

        var citations = JsonDocument.Parse("""{"citations":[{"id":"c1","documentTitle":"Law"}]}""");
        var doneData = JsonDocument.Parse("""{"content":"Final answer","workflow_status":"completed"}""");

        _aiServiceClient.ConsultLegalStreamAsync(
                "Hello legal AI",
                "single_agent",
                Arg.Any<IReadOnlyList<ConversationHistoryItem>>(),
                Arg.Any<CancellationToken>())
            .Returns(StreamEvents(
                new AiStreamEvent("meta", JsonDocument.Parse("""{"request_id":"r1","run_id":"run1"}""")),
                new AiStreamEvent("status", JsonDocument.Parse("""{"stage":"retrieve","label":"Retrieving"}""")),
                new AiStreamEvent("citations", citations),
                new AiStreamEvent("done", doneData)));

        _messageService.CreateMessageAsync(
                conversationId,
                "assistant",
                "Final answer",
                userMsg.Id,
                Arg.Any<JsonDocument?>(),
                Arg.Any<CancellationToken>())
            .Returns(assistantMsg);

        var command = new StreamMessageCommand(conversationId, "user", "Hello legal AI");

        // Act
        var events = await CollectAsync(await _handler.Handle(command, CancellationToken.None));

        // Assert
        events.Select(e => e.EventType).Should().Equal("meta", "status", "citations", "done");

        var finalDone = events[^1];
        finalDone.Data.Should().NotBeNull();
        finalDone.Data!.RootElement.GetProperty("assistantMessageId").GetString().Should().Be(assistantMsg.Id.ToString());
        finalDone.Data.RootElement.GetProperty("conversationId").GetString().Should().Be(conversationId.ToString());
        finalDone.Data.RootElement.GetProperty("content").GetString().Should().Be("Final answer");

        _ = _aiServiceClient.Received(1).ConsultLegalStreamAsync(
            "Hello legal AI",
            "single_agent",
            Arg.Any<IReadOnlyList<ConversationHistoryItem>>(),
            Arg.Any<CancellationToken>());
        await _messageService.Received(1).CreateMessageAsync(
            conversationId,
            "assistant",
            "Final answer",
            userMsg.Id,
            Arg.Any<JsonDocument?>(),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithLawyerRole_ShouldUseMultiAgentWorkflowMode()
    {
        // Arrange
        var conversationId = Guid.CreateVersion7();
        var userId = SetupAuthenticatedUser("Lawyer");
        SetupConversation(userId, conversationId);

        var userMsg = ConversationMessage.CreateUserMessage(conversationId, "Phân tích điều khoản");
        var assistantMsg = ConversationMessage.CreateAssistantMessage(conversationId, "Trả lời", userMsg.Id);
        _messageService.CreateMessageAsync(conversationId, "user", "Phân tích điều khoản", null, null, Arg.Any<CancellationToken>())
            .Returns(userMsg);

        _aiServiceClient.ConsultLegalStreamAsync(
                "Phân tích điều khoản",
                "multi_agent",
                Arg.Any<IReadOnlyList<ConversationHistoryItem>>(),
                Arg.Any<CancellationToken>())
            .Returns(StreamEvents(
                new AiStreamEvent("done", JsonDocument.Parse("""{"content":"Trả lời"}"""))));

        _messageService.CreateMessageAsync(
                conversationId,
                "assistant",
                "Trả lời",
                userMsg.Id,
                Arg.Any<JsonDocument?>(),
                Arg.Any<CancellationToken>())
            .Returns(assistantMsg);

        var command = new StreamMessageCommand(conversationId, "user", "Phân tích điều khoản");

        // Act
        var events = await CollectAsync(await _handler.Handle(command, CancellationToken.None));

        // Assert
        events.Should().ContainSingle(e => e.EventType == "done");
        _ = _aiServiceClient.Received(1).ConsultLegalStreamAsync(
            "Phân tích điều khoản",
            "multi_agent",
            Arg.Any<IReadOnlyList<ConversationHistoryItem>>(),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenErrorEventReceivedBeforeDone_ShouldYieldError_AndPersistOnlyUserMessage()
    {
        // Arrange
        var conversationId = Guid.CreateVersion7();
        var userId = SetupAuthenticatedUser("User");
        SetupConversation(userId, conversationId);

        var userMsg = ConversationMessage.CreateUserMessage(conversationId, "Hello legal AI");
        _messageService.CreateMessageAsync(conversationId, "user", "Hello legal AI", null, null, Arg.Any<CancellationToken>())
            .Returns(userMsg);

        _aiServiceClient.ConsultLegalStreamAsync(
                "Hello legal AI",
                "single_agent",
                Arg.Any<IReadOnlyList<ConversationHistoryItem>>(),
                Arg.Any<CancellationToken>())
            .Returns(StreamEvents(
                new AiStreamEvent("meta", JsonDocument.Parse("""{"request_id":"r1"}""")),
                new AiStreamEvent("error", JsonDocument.Parse("""{"schema_version":"consultation-error-v1","error":{"code":"internal","message":"boom","retryable":true}}"""))));

        var command = new StreamMessageCommand(conversationId, "user", "Hello legal AI");

        // Act
        var events = await CollectAsync(await _handler.Handle(command, CancellationToken.None));

        // Assert
        events.Select(e => e.EventType).Should().Equal("meta", "error");
        await _messageService.DidNotReceive().CreateMessageAsync(
            conversationId,
            "assistant",
            Arg.Any<string>(),
            Arg.Any<Guid?>(),
            Arg.Any<JsonDocument?>(),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenAiClientThrowsBeforeDone_ShouldYieldErrorEvent_AndPersistOnlyUserMessage()
    {
        // Arrange
        var conversationId = Guid.CreateVersion7();
        var userId = SetupAuthenticatedUser("User");
        SetupConversation(userId, conversationId);

        var userMsg = ConversationMessage.CreateUserMessage(conversationId, "Hello legal AI");
        _messageService.CreateMessageAsync(conversationId, "user", "Hello legal AI", null, null, Arg.Any<CancellationToken>())
            .Returns(userMsg);

        _aiServiceClient.ConsultLegalStreamAsync(
                "Hello legal AI",
                "single_agent",
                Arg.Any<IReadOnlyList<ConversationHistoryItem>>(),
                Arg.Any<CancellationToken>())
            .Returns(ThrowingStream(new HttpRequestException("AI service unavailable")));

        var command = new StreamMessageCommand(conversationId, "user", "Hello legal AI");

        // Act
        var events = await CollectAsync(await _handler.Handle(command, CancellationToken.None));

        // Assert
        events.Should().ContainSingle(e => e.EventType == "error");
        events[^1].Data!.RootElement.GetProperty("schema_version").GetString()
            .Should().Be("consultation-error-v1");
        await _messageService.DidNotReceive().CreateMessageAsync(
            conversationId,
            "assistant",
            Arg.Any<string>(),
            Arg.Any<Guid?>(),
            Arg.Any<JsonDocument?>(),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenRetryWithLatestUserMessage_ShouldReusePersistedUserMessage_AndStreamAssistantReply()
    {
        // Arrange
        var conversationId = Guid.CreateVersion7();
        var userId = SetupAuthenticatedUser("User");
        _conversationService.GetConversationByIdAsync(conversationId, Arg.Any<CancellationToken>())
            .Returns(Conversation.Create(userId, "My Chat"));

        var priorMsg = ConversationMessage.CreateUserMessage(conversationId, "Previous question");
        var failedUserMsg = ConversationMessage.CreateUserMessage(conversationId, "Retry this question");
        var assistantMsg = ConversationMessage.CreateAssistantMessage(conversationId, "Recovered answer", failedUserMsg.Id);

        _messageService.GetMessagesByConversationIdAsync(conversationId, Arg.Any<CancellationToken>())
            .Returns(new List<ConversationMessage> { priorMsg, failedUserMsg });

        _aiServiceClient.ConsultLegalStreamAsync(
                "Retry this question",
                "single_agent",
                Arg.Is<IReadOnlyList<ConversationHistoryItem>>(h =>
                    h.Count == 1 && h[0].Content == "Previous question"),
                Arg.Any<CancellationToken>())
            .Returns(StreamEvents(
                new AiStreamEvent("done", JsonDocument.Parse("""{"content":"Recovered answer"}"""))));

        _messageService.CreateMessageAsync(
                conversationId,
                "assistant",
                "Recovered answer",
                failedUserMsg.Id,
                Arg.Any<JsonDocument?>(),
                Arg.Any<CancellationToken>())
            .Returns(assistantMsg);

        var command = new StreamMessageCommand(conversationId, "user", string.Empty, IsRetry: true);

        // Act
        var events = await CollectAsync(await _handler.Handle(command, CancellationToken.None));

        // Assert
        events.Should().ContainSingle(e => e.EventType == "done");
        events[^1].Data!.RootElement.GetProperty("assistantMessageId").GetString().Should().Be(assistantMsg.Id.ToString());
        await _messageService.DidNotReceive().CreateMessageAsync(
            conversationId,
            "user",
            Arg.Any<string>(),
            Arg.Any<Guid?>(),
            Arg.Any<JsonDocument?>(),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenRetryAndNoUserMessageExists_ShouldThrowNotFoundException()
    {
        // Arrange
        var conversationId = Guid.CreateVersion7();
        var userId = SetupAuthenticatedUser("User");
        SetupConversation(userId, conversationId);

        var command = new StreamMessageCommand(conversationId, "user", string.Empty, IsRetry: true);

        // Act
        var act = () => _handler.Handle(command, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<NotFoundException>();
    }

    private static async IAsyncEnumerable<AiStreamEvent> StreamEvents(params AiStreamEvent[] events)
    {
        foreach (var sseEvent in events)
        {
            await Task.Yield();
            yield return sseEvent;
        }
    }

    private static async IAsyncEnumerable<AiStreamEvent> ThrowingStream(Exception exception)
    {
        await Task.Yield();
        throw exception;

#pragma warning disable CS0162 // Unreachable code detected
        yield break;
#pragma warning restore CS0162
    }
}
