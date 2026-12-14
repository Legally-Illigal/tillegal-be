using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Tillegal.Api.Contracts.Auth;
using Tillegal.Api.Contracts.Users;
using Tillegal.IntegrationTests.Infrastructure;

namespace Tillegal.IntegrationTests;

public sealed partial class AuthFlowIntegrationTests : IDisposable
{
    private readonly TillegalWebApplicationFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [GeneratedRegex(@"\b(\d{6})\b")]
    private static partial Regex SixDigitOtpRegex();

    [Fact]
    public async Task Register_VerifyOtp_Login_GetProfile_AndLogout_EndToEndFlow_ShouldSucceed()
    {
        await _factory.EnsureRolesSeededAsync();
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true
        });

        const string email = "newuser@tillegal.test";
        const string password = "Password@123";
        const string fullName = "Nguyen Van A";

        // 1. Register
        var registerResponse = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterApiRequest(email, password, fullName, "0901234567"));

        registerResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var registerBody = await registerResponse.Content.ReadFromJsonAsync<RegisterApiResponse>();
        registerBody.Should().NotBeNull();
        registerBody!.ExpirationMinutes.Should().BeGreaterThan(0);

        // Extract 6-digit OTP from captured verification email
        var sentEmail = _factory.EmailService.SentEmails.LastOrDefault(e => e.Recipient == email);
        sentEmail.Should().NotBeNull();
        var otpMatch = SixDigitOtpRegex().Match(sentEmail!.HtmlBody);
        otpMatch.Success.Should().BeTrue("verification email should contain a 6-digit OTP");
        var otp = otpMatch.Groups[1].Value;

        // 2. Verify registration with OTP
        var verifyResponse = await client.PostAsJsonAsync(
            "/api/auth/verify-registration",
            new VerifyRegistrationApiRequest(email, otp));

        verifyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var verifyBody = await verifyResponse.Content.ReadFromJsonAsync<VerifyRegistrationApiResponse>();
        verifyBody.Should().NotBeNull();
        verifyBody!.Email.Should().Be(email);
        verifyBody.FullName.Should().Be(fullName);

        // 3. Login -> issues HttpOnly access_token cookie
        var loginResponse = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginApiRequest(email, password));

        loginResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        loginResponse.Headers.TryGetValues("Set-Cookie", out var setCookies).Should().BeTrue();
        setCookies!.Should().Contain(c => c.Contains("access_token=") && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));

        var loginBody = await loginResponse.Content.ReadFromJsonAsync<LoginApiResponse>();
        loginBody.Should().NotBeNull();
        loginBody!.User.Email.Should().Be(email);
        loginBody.User.Role.Should().Be("User");

        // 4. Access protected endpoint using cookie
        var profileResponse = await client.GetAsync("/api/users/me");
        profileResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var profile = await profileResponse.Content.ReadFromJsonAsync<UserProfileApiResponse>();
        profile.Should().NotBeNull();
        profile!.Email.Should().Be(email);
        profile.FullName.Should().Be(fullName);

        // 5. Logout -> clears cookie
        var logoutResponse = await client.PostAsync("/api/auth/logout", content: null);
        logoutResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        // 6. Accessing protected endpoint after logout -> 401
        var afterLogoutResponse = await client.GetAsync("/api/users/me");
        afterLogoutResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Login_WithInvalidPassword_ShouldReturn401ProblemDetails()
    {
        await _factory.SeedUserAsync("user1@tillegal.test", "CorrectPass@123", "User One");
        using var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginApiRequest("user1@tillegal.test", "WrongPass@123"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Status.Should().Be(401);
    }

    [Fact]
    public async Task Register_WithInvalidPayload_ShouldReturn400ValidationProblemDetails()
    {
        using var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterApiRequest("not-an-email", "123", ""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");

        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Status.Should().Be(400);
        problem.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ProtectedEndpoint_WithoutAuthentication_ShouldReturn401()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/users/me");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
