using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Tillegal.Api.Contracts.Admin;
using Tillegal.Api.Contracts.Auth;
using Tillegal.IntegrationTests.Infrastructure;

namespace Tillegal.IntegrationTests;

public sealed class AdminRbacIntegrationTests : IDisposable
{
    private readonly TillegalWebApplicationFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task AdminUsersEndpoint_AccessedByRegularUser_ShouldReturn403Forbidden()
    {
        await _factory.SeedUserAsync("normal@tillegal.test", "Password@123", "Normal User", "User");
        using var client = await _factory.CreateAuthenticatedClientAsync("normal@tillegal.test", "Password@123");

        var response = await client.GetAsync("/api/admin/users");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_CanListUsers_GrantLawyerRole_AndDeactivateUser()
    {
        await _factory.SeedUserAsync("admin@tillegal.test", "AdminPass@123", "System Admin", "Admin");
        var targetUser = await _factory.SeedUserAsync("target@tillegal.test", "UserPass@123", "Target User", "User");

        using var adminClient = await _factory.CreateAuthenticatedClientAsync("admin@tillegal.test", "AdminPass@123");

        // 1. List users
        var listResponse = await adminClient.GetAsync("/api/admin/users?pageNumber=1&pageSize=10");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var paged = await listResponse.Content.ReadFromJsonAsync<PagedAdminUsersApiResponse>();
        paged.Should().NotBeNull();
        paged!.TotalCount.Should().BeGreaterThanOrEqualTo(2);

        // 2. Grant Lawyer role
        var grantResponse = await adminClient.PutAsync($"/api/admin/users/{targetUser.Id}/grant-lawyer", content: null);
        grantResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var granted = await grantResponse.Content.ReadFromJsonAsync<AdminUserApiResponse>();
        granted.Should().NotBeNull();
        granted!.RoleName.Should().Be("Lawyer");

        // 3. Deactivate target user
        var deactivateResponse = await adminClient.PutAsJsonAsync(
            $"/api/admin/users/{targetUser.Id}/status",
            new UpdateUserStatusApiRequest(IsActive: false));
        deactivateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var deactivated = await deactivateResponse.Content.ReadFromJsonAsync<AdminUserApiResponse>();
        deactivated!.IsActive.Should().BeFalse();

        // 4. Deactivated user can no longer log in
        using var anonClient = _factory.CreateClient();
        var loginAttempt = await anonClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginApiRequest("target@tillegal.test", "UserPass@123"));
        loginAttempt.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
