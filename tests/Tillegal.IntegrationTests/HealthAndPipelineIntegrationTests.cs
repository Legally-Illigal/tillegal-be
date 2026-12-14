using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Tillegal.Api.Contracts.Auth;
using Tillegal.IntegrationTests.Infrastructure;

namespace Tillegal.IntegrationTests;

public sealed class HealthAndPipelineIntegrationTests : IClassFixture<TillegalWebApplicationFactory>
{
    private readonly TillegalWebApplicationFactory _factory;

    public HealthAndPipelineIntegrationTests(TillegalWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.RateLimitService.Reset();
    }

    [Fact]
    public async Task Healthz_ShouldReturnHealthyAndCorrelationIdHeader()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/healthz");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Contains("X-Correlation-ID").Should().BeTrue();

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("status").GetString().Should().Be("Healthy");
    }

    [Fact]
    public async Task Readyz_ShouldReturnHealthyWhenDatabaseIsReachable()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/readyz");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("status").GetString().Should().Be("Healthy");
    }

    [Fact]
    public async Task Request_WithCustomCorrelationId_ShouldEchoSameCorrelationId()
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/healthz");
        request.Headers.Add("X-Correlation-ID", "report-trace-2026");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("X-Correlation-ID").Should().ContainSingle("report-trace-2026");
    }

    [Fact]
    public async Task LoginEndpoint_WhenExceedingRateLimit_ShouldReturn429ProblemDetails()
    {
        using var factory = new TillegalWebApplicationFactory();
        using var client = factory.CreateClient();
        var payload = new LoginApiRequest("ratelimit@tillegal.test", "WrongPass123!");

        // Login policy permit limit in test config is 5 requests per 60s
        for (var i = 0; i < 5; i++)
        {
            var attempt = await client.PostAsJsonAsync("/api/auth/login", payload);
            attempt.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        var blockedResponse = await client.PostAsJsonAsync("/api/auth/login", payload);

        blockedResponse.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        blockedResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        blockedResponse.Headers.Contains("Retry-After").Should().BeTrue();
        blockedResponse.Headers.GetValues("X-RateLimit-Limit").Should().ContainSingle("5");
        blockedResponse.Headers.GetValues("X-RateLimit-Remaining").Should().ContainSingle("0");

        var problem = await blockedResponse.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Status.Should().Be(429);
        problem.Title.Should().Be("Too Many Requests");
    }
}
