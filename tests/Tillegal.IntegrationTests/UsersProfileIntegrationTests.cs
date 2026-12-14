using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Tillegal.Api.Contracts.Auth;
using Tillegal.Api.Contracts.Users;
using Tillegal.IntegrationTests.Infrastructure;

namespace Tillegal.IntegrationTests;

public sealed class UsersProfileIntegrationTests : IDisposable
{
    private readonly TillegalWebApplicationFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task UpdateProfile_ShouldPersistNewFullNameAndPhoneNumber()
    {
        await _factory.SeedUserAsync("profile@tillegal.test", "Password@123", "Old Name");
        using var client = await _factory.CreateAuthenticatedClientAsync("profile@tillegal.test", "Password@123");

        var updateResponse = await client.PutAsJsonAsync(
            "/api/users/me",
            new UpdateUserProfileApiRequest("Tran Thi B", "0987654321"));

        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await updateResponse.Content.ReadFromJsonAsync<UserProfileApiResponse>();
        updated.Should().NotBeNull();
        updated!.FullName.Should().Be("Tran Thi B");
        updated.PhoneNumber.Should().Be("0987654321");

        var getResponse = await client.GetAsync("/api/users/me");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetched = await getResponse.Content.ReadFromJsonAsync<UserProfileApiResponse>();
        fetched!.FullName.Should().Be("Tran Thi B");
        fetched.PhoneNumber.Should().Be("0987654321");
    }

    [Fact]
    public async Task ChangePassword_ShouldInvalidateOldPasswordAndAllowNewPassword()
    {
        await _factory.SeedUserAsync("changepw@tillegal.test", "OldPass@123", "Change Pw User");
        using var client = await _factory.CreateAuthenticatedClientAsync("changepw@tillegal.test", "OldPass@123");

        var changeResponse = await client.PutAsJsonAsync(
            "/api/users/me/password",
            new ChangePasswordApiRequest("NewPass@456"));

        changeResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var anonClient = _factory.CreateClient();
        var oldLogin = await anonClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginApiRequest("changepw@tillegal.test", "OldPass@123"));
        oldLogin.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var newLogin = await anonClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginApiRequest("changepw@tillegal.test", "NewPass@456"));
        newLogin.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DeactivateAccount_ShouldReturn204AndPreventFutureLogin()
    {
        await _factory.SeedUserAsync("deactivate@tillegal.test", "Password@123", "Deactivate User");
        using var client = await _factory.CreateAuthenticatedClientAsync("deactivate@tillegal.test", "Password@123");

        var deleteResponse = await client.DeleteAsync("/api/users/me");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var anonClient = _factory.CreateClient();
        var loginResponse = await anonClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginApiRequest("deactivate@tillegal.test", "Password@123"));
        loginResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
