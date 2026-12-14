using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Tillegal.Application.Common.Interfaces;
using Tillegal.Application.Common.Models;

namespace Tillegal.IntegrationTests.Infrastructure;

public sealed class InMemoryCacheService : ICacheService
{
    private readonly ConcurrentDictionary<string, byte[]> _store = new();

    public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        _store.TryGetValue(key, out var value);
        return Task.FromResult(value);
    }

    public Task SetAsync(
        string key,
        byte[] value,
        TimeSpan? absoluteExpiration = null,
        CancellationToken cancellationToken = default)
    {
        _store[key] = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        _store.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public void Clear() => _store.Clear();
}

public sealed record CapturedEmail(string Recipient, string Subject, string HtmlBody);

public sealed class InMemoryEmailService : IEmailService
{
    private readonly ConcurrentQueue<CapturedEmail> _emails = new();

    public IReadOnlyCollection<CapturedEmail> SentEmails => _emails.ToArray();

    public Task SendAsync(
        string recipient,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken = default)
    {
        _emails.Enqueue(new CapturedEmail(recipient, subject, htmlBody));
        return Task.CompletedTask;
    }

    public void Clear()
    {
        while (_emails.TryDequeue(out _))
        {
        }
    }
}

public sealed class InMemoryRateLimitService : IRateLimitService
{
    private readonly ConcurrentDictionary<string, int> _counters = new();

    public bool Enabled { get; set; } = true;

    public Task<RateLimitCheckResult> CheckRateLimitAsync(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled)
        {
            return Task.FromResult(new RateLimitCheckResult(
                IsAllowed: true,
                CurrentCount: 1,
                Remaining: Math.Max(0, permitLimit - 1),
                RetryAfter: TimeSpan.Zero,
                ResetAt: DateTimeOffset.UtcNow.Add(window)));
        }

        var count = _counters.AddOrUpdate(partitionKey, 1, (_, current) => current + 1);
        var isAllowed = count <= permitLimit;
        var remaining = Math.Max(0, permitLimit - count);
        var retryAfter = isAllowed ? TimeSpan.Zero : window;

        return Task.FromResult(new RateLimitCheckResult(
            IsAllowed: isAllowed,
            CurrentCount: count,
            Remaining: remaining,
            RetryAfter: retryAfter,
            ResetAt: DateTimeOffset.UtcNow.Add(window)));
    }

    public void Reset() => _counters.Clear();
}

public sealed class FakeAiServiceClient : IAiServiceClient
{
    public string? LastPrompt { get; private set; }
    public string? LastWorkflowMode { get; private set; }
    public bool ShouldThrow { get; set; }

    public Task<string?> TriggerCrawlAsync(DateOnly crawlDate, CancellationToken cancellationToken = default)
    {
        if (ShouldThrow)
        {
            throw new HttpRequestException("Simulated AI crawl failure");
        }

        return Task.FromResult<string?>($"job-{crawlDate:yyyy-MM-dd}");
    }

    public Task<AiConsultationResult> ConsultLegalAsync(
        string prompt,
        string workflowMode,
        IReadOnlyList<ConversationHistoryItem>? history = null,
        CancellationToken cancellationToken = default)
    {
        LastPrompt = prompt;
        LastWorkflowMode = workflowMode;

        if (ShouldThrow)
        {
            throw new HttpRequestException("Simulated AI consultation failure");
        }

        return Task.FromResult(new AiConsultationResult(
            Content: $"[{workflowMode}] Tư vấn pháp lý cho câu hỏi: {prompt}",
            Citations: JsonDocument.Parse("""[{"source":"Bộ luật Lao động 2019","article":"Điều 24"}]""")));
    }

    public async IAsyncEnumerable<AiStreamEvent> ConsultLegalStreamAsync(
        string prompt,
        string workflowMode,
        IReadOnlyList<ConversationHistoryItem>? history = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        LastPrompt = prompt;
        LastWorkflowMode = workflowMode;

        if (ShouldThrow)
        {
            throw new HttpRequestException("Simulated AI stream failure");
        }

        yield return new AiStreamEvent(
            "meta",
            JsonDocument.Parse($$"""{"workflow_mode":"{{workflowMode}}"}"""));

        await Task.Yield();

        var answer = $"[{workflowMode}] Phản hồi SSE cho: {prompt}";
        yield return new AiStreamEvent(
            "done",
            JsonDocument.Parse(JsonSerializer.Serialize(new { content = answer })));
    }
}

public sealed class InMemoryStorageService : IStorageService
{
    private readonly ConcurrentDictionary<string, StoredObject> _objects = new();

    public async Task UploadAsync(
        string objectKey,
        Stream content,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        using var memoryStream = new MemoryStream();
        await content.CopyToAsync(memoryStream, cancellationToken);
        _objects[objectKey] = new StoredObject(memoryStream.ToArray(), contentType);
    }

    public Task<StoredObject?> DownloadAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        _objects.TryGetValue(objectKey, out var stored);
        return Task.FromResult(stored);
    }

    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        _objects.TryRemove(objectKey, out _);
        return Task.CompletedTask;
    }
}

public sealed class FakeGoogleIdentityTokenValidator : IGoogleIdentityTokenValidator
{
    public GoogleIdentity? NextIdentity { get; set; }

    public Task<GoogleIdentity> ValidateAsync(string idToken, CancellationToken cancellationToken = default)
    {
        if (NextIdentity is null)
        {
            throw new Tillegal.Application.Common.Exceptions.GoogleIdentityTokenException(
                "Invalid Google ID token.",
                new InvalidOperationException("No fake Google identity configured."));
        }

        return Task.FromResult(NextIdentity);
    }
}
