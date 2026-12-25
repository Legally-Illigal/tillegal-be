using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tillegal.Application.Common.Interfaces;
using Tillegal.Application.Common.Models;
using Tillegal.Application.Common.Streaming;
using Tillegal.Infrastructure.Options;

namespace Tillegal.Infrastructure.ExternalServices.Ai;

public sealed class AiServiceClient : IAiServiceClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<AiServiceClient> _logger;
    private readonly AiServiceOptions _options;

    public AiServiceClient(HttpClient httpClient, IOptions<AiServiceOptions> options, ILogger<AiServiceClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
        // The AI workflow deadline is up to ~120s; the default HttpClient timeout (100s)
        // would abort the consultation before the AI Service finishes.
        _httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(30, _options.TimeoutSeconds));
    }

    private string BuildRequestUrl(string endpoint)
    {
        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? "http://127.0.0.1:8000"
            : _options.BaseUrl.TrimEnd('/');
        return $"{baseUrl}{endpoint}";
    }

    private void ConfigureServiceAuth(HttpRequestMessage request)
    {
        if (!string.IsNullOrWhiteSpace(_options.ServiceToken))
        {
            request.Headers.Add("X-AI-Service-Token", _options.ServiceToken);
        }
    }

    public async Task<string?> TriggerCrawlAsync(DateOnly crawlDate, CancellationToken cancellationToken = default)
    {
        var formattedDate = crawlDate.ToString("yyyy-MM-dd");
        var requestUrl = BuildRequestUrl("/ingestion/vbpl/crawl");

        _logger.LogInformation("Dispatching crawl request to AI Service at {RequestUrl} for date {CrawlDate}", requestUrl, formattedDate);

        var payload = new CrawlPayload(formattedDate);
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl)
        {
            Content = JsonContent.Create(payload)
        };
        ConfigureServiceAuth(request);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<CrawlResponse>(cancellationToken: cancellationToken);
        _logger.LogInformation("AI Service crawl responded with job ID {JobId} for date {CrawlDate}", result?.Id, formattedDate);

        return result?.Id;
    }

    public async Task<AiConsultationResult> ConsultLegalAsync(
        string prompt,
        string workflowMode,
        IReadOnlyList<ConversationHistoryItem>? history = null,
        CancellationToken cancellationToken = default)
    {
        var requestUrl = BuildRequestUrl(
            string.IsNullOrWhiteSpace(_options.ConsultationEndpoint)
                ? "/consultation"
                : (_options.ConsultationEndpoint.StartsWith('/') ? _options.ConsultationEndpoint : "/" + _options.ConsultationEndpoint));

        _logger.LogInformation("Dispatching legal consultation request to AI Service at {RequestUrl} with workflow mode {WorkflowMode}", requestUrl, workflowMode);

        var payload = new ConsultationPayload(
            Prompt: prompt,
            WorkflowMode: workflowMode,
            History: history?.Select(h => new HistoryItemPayload(h.Role, h.Content)).ToList());

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl)
        {
            Content = JsonContent.Create(payload)
        };
        ConfigureServiceAuth(request);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<ConsultationResponse>(cancellationToken: cancellationToken);
        _logger.LogInformation("AI Service consultation responded successfully with workflow mode {WorkflowMode}", workflowMode);

        return new AiConsultationResult(
            Content: result?.Content ?? string.Empty,
            Citations: result?.Citations);
    }

    public async IAsyncEnumerable<AiStreamEvent> ConsultLegalStreamAsync(
        string prompt,
        string workflowMode,
        IReadOnlyList<ConversationHistoryItem>? history = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var requestUrl = BuildRequestUrl("/consultation/stream");

        _logger.LogInformation(
            "Dispatching streaming legal consultation request to AI Service at {RequestUrl} with workflow mode {WorkflowMode}",
            requestUrl,
            workflowMode);

        var streamStopwatch = Stopwatch.StartNew();

        var payload = new ConsultationPayload(
            Prompt: prompt,
            WorkflowMode: workflowMode,
            History: history?.Select(h => new HistoryItemPayload(h.Role, h.Content)).ToList());

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl)
        {
            Content = JsonContent.Create(payload)
        };
        ConfigureServiceAuth(request);

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "AI Service streaming consultation failed with status code {StatusCode} after {ElapsedMilliseconds} ms",
                (int)response.StatusCode,
                streamStopwatch.ElapsedMilliseconds);
            throw new HttpRequestException(
                $"AI Service streaming consultation failed with status code {(int)response.StatusCode}.");
        }

        _logger.LogInformation(
            "AI Service streaming consultation response headers received after {ElapsedMilliseconds} ms (workflow mode {WorkflowMode})",
            streamStopwatch.ElapsedMilliseconds,
            workflowMode);

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        var eventCount = 0;
        await foreach (var sseEvent in SseStreamParser.ParseAsync(reader, cancellationToken))
        {
            eventCount++;
            if (eventCount == 1)
            {
                _logger.LogInformation(
                    "AI Service streaming consultation first event received after {ElapsedMilliseconds} ms",
                    streamStopwatch.ElapsedMilliseconds);
            }

            yield return sseEvent;
        }

        _logger.LogInformation(
            "AI Service streaming consultation finished after {ElapsedMilliseconds} ms with {EventCount} events (workflow mode {WorkflowMode})",
            streamStopwatch.ElapsedMilliseconds,
            eventCount,
            workflowMode);
    }

    private sealed record CrawlPayload(
        [property: JsonPropertyName("crawl_date")] string CrawlDate);

    private sealed record CrawlResponse(
        [property: JsonPropertyName("id")] string? Id);

    private sealed record ConsultationPayload(
        [property: JsonPropertyName("prompt")] string Prompt,
        [property: JsonPropertyName("workflow_mode")] string WorkflowMode,
        [property: JsonPropertyName("history")] IReadOnlyList<HistoryItemPayload>? History);

    private sealed record HistoryItemPayload(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    private sealed record ConsultationResponse(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("citations")] JsonDocument? Citations);
}
