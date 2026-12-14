using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Tillegal.Api.Contracts.Conversations;
using Tillegal.Api.Contracts.Messages;
using Tillegal.IntegrationTests.Infrastructure;

namespace Tillegal.IntegrationTests;

public sealed class ConversationsAndMessagesIntegrationTests : IDisposable
{
    private readonly TillegalWebApplicationFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task ConversationCrud_ShouldCreateListUpdateAndSoftDelete()
    {
        await _factory.SeedUserAsync("conv@tillegal.test", "Password@123", "Conv User");
        using var client = await _factory.CreateAuthenticatedClientAsync("conv@tillegal.test", "Password@123");

        // Create
        var createResponse = await client.PostAsJsonAsync(
            "/api/conversations",
            new CreateConversationApiRequest("Tư vấn hợp đồng lao động"));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<ConversationApiResponse>();
        created.Should().NotBeNull();
        created!.Title.Should().Be("Tư vấn hợp đồng lao động");

        // List
        var listResponse = await client.GetAsync("/api/conversations");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var list = await listResponse.Content.ReadFromJsonAsync<List<ConversationApiResponse>>();
        list.Should().ContainSingle(c => c.Id == created.Id);

        // Update
        var updateResponse = await client.PutAsJsonAsync(
            $"/api/conversations/{created.Id}",
            new UpdateConversationApiRequest("Tư vấn thử việc 2026"));
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await updateResponse.Content.ReadFromJsonAsync<ConversationApiResponse>();
        updated!.Title.Should().Be("Tư vấn thử việc 2026");

        // Delete (soft-delete)
        var deleteResponse = await client.DeleteAsync($"/api/conversations/{created.Id}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Fetch after soft-delete -> 404
        var getDeleted = await client.GetAsync($"/api/conversations/{created.Id}");
        getDeleted.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Conversation_AccessedByDifferentUser_ShouldReturn403Forbidden()
    {
        await _factory.SeedUserAsync("owner@tillegal.test", "Password@123", "Owner User");
        await _factory.SeedUserAsync("other@tillegal.test", "Password@123", "Other User");

        using var ownerClient = await _factory.CreateAuthenticatedClientAsync("owner@tillegal.test", "Password@123");
        using var otherClient = await _factory.CreateAuthenticatedClientAsync("other@tillegal.test", "Password@123");

        var createResponse = await ownerClient.PostAsJsonAsync(
            "/api/conversations",
            new CreateConversationApiRequest("Hội thoại riêng tư"));
        var conversation = await createResponse.Content.ReadFromJsonAsync<ConversationApiResponse>();

        var forbiddenResponse = await otherClient.GetAsync($"/api/conversations/{conversation!.Id}");

        forbiddenResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CreateMessage_ByRegularUser_ShouldDispatchSingleAgentAndPersistMessages()
    {
        await _factory.SeedUserAsync("regular@tillegal.test", "Password@123", "Regular User", "User");
        using var client = await _factory.CreateAuthenticatedClientAsync("regular@tillegal.test", "Password@123");

        var convResponse = await client.PostAsJsonAsync("/api/conversations", new CreateConversationApiRequest("Hỏi luật"));
        var conversation = await convResponse.Content.ReadFromJsonAsync<ConversationApiResponse>();

        var msgResponse = await client.PostAsJsonAsync(
            $"/api/conversations/{conversation!.Id}/messages",
            new CreateMessageApiRequest("user", "Thời gian thử việc tối đa là bao lâu?"));

        msgResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var assistantMsg = await msgResponse.Content.ReadFromJsonAsync<MessageApiResponse>();
        assistantMsg.Should().NotBeNull();
        assistantMsg!.Role.Should().Be("assistant");
        assistantMsg.ParentMessageId.Should().NotBeNull();
        assistantMsg.Content.Should().Contain("[single_agent]");
        _factory.AiServiceClient.LastWorkflowMode.Should().Be("single_agent");

        // Verify both user and assistant messages are retrievable via cursor pagination
        var historyResponse = await client.GetAsync($"/api/conversations/{conversation.Id}/messages?limit=10");
        historyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var paged = await historyResponse.Content.ReadFromJsonAsync<CursorPagedMessagesApiResponse>();
        paged.Should().NotBeNull();
        paged!.Data.Should().HaveCount(2);
        paged.Data[0].Role.Should().Be("user");
        paged.Data[1].Role.Should().Be("assistant");
        paged.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task CreateMessage_ByLawyer_ShouldDispatchMultiAgentWorkflow()
    {
        await _factory.SeedUserAsync("lawyer@tillegal.test", "Password@123", "Lawyer User", "Lawyer");
        using var client = await _factory.CreateAuthenticatedClientAsync("lawyer@tillegal.test", "Password@123");

        var convResponse = await client.PostAsJsonAsync("/api/conversations", new CreateConversationApiRequest("Phân tích án lệ"));
        var conversation = await convResponse.Content.ReadFromJsonAsync<ConversationApiResponse>();

        var msgResponse = await client.PostAsJsonAsync(
            $"/api/conversations/{conversation!.Id}/messages",
            new CreateMessageApiRequest("user", "Phân tích tranh chấp hợp đồng thương mại"));

        msgResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var assistantMsg = await msgResponse.Content.ReadFromJsonAsync<MessageApiResponse>();
        assistantMsg!.Content.Should().Contain("[multi_agent]");
        _factory.AiServiceClient.LastWorkflowMode.Should().Be("multi_agent");
    }

    [Fact]
    public async Task StreamMessage_ShouldReturnSseEventsAndPersistConversationExchange()
    {
        await _factory.SeedUserAsync("stream@tillegal.test", "Password@123", "Stream User", "User");
        using var client = await _factory.CreateAuthenticatedClientAsync("stream@tillegal.test", "Password@123");

        var convResponse = await client.PostAsJsonAsync("/api/conversations", new CreateConversationApiRequest("SSE Test"));
        var conversation = await convResponse.Content.ReadFromJsonAsync<ConversationApiResponse>();

        var streamResponse = await client.PostAsJsonAsync(
            $"/api/conversations/{conversation!.Id}/messages/stream",
            new CreateMessageApiRequest("user", "Quy định về nghỉ phép năm?"));

        streamResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        streamResponse.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");

        var sseBody = await streamResponse.Content.ReadAsStringAsync();
        sseBody.Should().Contain("event: meta");
        sseBody.Should().Contain("event: done");
        sseBody.Should().Contain("assistantMessageId");

        var historyResponse = await client.GetAsync($"/api/conversations/{conversation.Id}/messages?limit=10");
        var paged = await historyResponse.Content.ReadFromJsonAsync<CursorPagedMessagesApiResponse>();
        paged!.Data.Should().HaveCount(2);
    }

    [Fact]
    public async Task CreateMessage_WhenAiFailsThenBodylessRetry_ShouldReusePersistedUserMessage()
    {
        await _factory.SeedUserAsync("retry@tillegal.test", "Password@123", "Retry User", "User");
        using var client = await _factory.CreateAuthenticatedClientAsync("retry@tillegal.test", "Password@123");

        var convResponse = await client.PostAsJsonAsync("/api/conversations", new CreateConversationApiRequest("Retry Test"));
        var conversation = await convResponse.Content.ReadFromJsonAsync<ConversationApiResponse>();

        // 1. Simulate AI failure -> user message is still persisted
        _factory.AiServiceClient.ShouldThrow = true;
        var failedResponse = await client.PostAsJsonAsync(
            $"/api/conversations/{conversation!.Id}/messages",
            new CreateMessageApiRequest("user", "Câu hỏi cần thử lại"));
        failedResponse.StatusCode.Should().Be(HttpStatusCode.InternalServerError);

        // 2. AI recovers -> send bodyless retry
        _factory.AiServiceClient.ShouldThrow = false;
        using var emptyJson = new StringContent("{}", Encoding.UTF8, "application/json");
        var retryResponse = await client.PostAsync(
            $"/api/conversations/{conversation.Id}/messages",
            emptyJson);

        retryResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        // Should have exactly 1 user message + 1 assistant reply (no duplicate user message)
        var historyResponse = await client.GetAsync($"/api/conversations/{conversation.Id}/messages?limit=10");
        var paged = await historyResponse.Content.ReadFromJsonAsync<CursorPagedMessagesApiResponse>();
        paged!.Data.Should().HaveCount(2);
        paged.Data.Count(m => m.Role == "user").Should().Be(1);
        paged.Data.Count(m => m.Role == "assistant").Should().Be(1);
    }
}
