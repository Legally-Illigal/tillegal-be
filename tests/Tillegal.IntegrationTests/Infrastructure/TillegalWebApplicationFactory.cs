using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tillegal.Api.Contracts.Auth;
using Tillegal.Application.Common.Interfaces;
using Tillegal.Persistence.Context;
using Tillegal.Persistence.DataModels;

namespace Tillegal.IntegrationTests.Infrastructure;

public sealed class TillegalWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _databaseName = $"TillegalIntegrationTests_{Guid.NewGuid():N}";

    public InMemoryCacheService CacheService { get; } = new();
    public InMemoryEmailService EmailService { get; } = new();
    public InMemoryRateLimitService RateLimitService { get; } = new();
    public FakeAiServiceClient AiServiceClient { get; } = new();
    public InMemoryStorageService StorageService { get; } = new();
    public FakeGoogleIdentityTokenValidator GoogleValidator { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        var testSettings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=localhost;Port=5432;Database=tillegal_test;Username=test;Password=test",
            ["Upstash:RedisRestUrl"] = "https://test.upstash.io",
            ["Upstash:RedisRestToken"] = "test_redis_token",
            ["Resend:ApiKey"] = "re_test_key",
            ["Resend:FromEmail"] = "noreply@tillegal.test",
            ["Supabase:Url"] = "https://test.supabase.co",
            ["Supabase:Bucket"] = "test-bucket",
            ["Supabase:ServiceKey"] = "test_supabase_service_key",
            ["Jwt:Issuer"] = "Tillegal.Test",
            ["Jwt:Audience"] = "Tillegal.Test.Client",
            ["Jwt:SigningKey"] = "TillegalIntegrationTestSigningKey_AtLeast32CharsLong!",
            ["Jwt:ExpirationMinutes"] = "60",
            ["GoogleAuth:ClientId"] = "test-google-client-id.apps.googleusercontent.com",
            ["BackgroundJobs:DailyCrawlEnabled"] = "false",
            ["RateLimiting:Global:PermitLimit"] = "100",
            ["RateLimiting:Global:WindowSeconds"] = "60",
            ["RateLimiting:Login:PermitLimit"] = "5",
            ["RateLimiting:Login:WindowSeconds"] = "60"
        };

        foreach (var (key, value) in testSettings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureAppConfiguration((_, configBuilder) =>
        {
            configBuilder.AddInMemoryCollection(testSettings);
        });

        builder.ConfigureServices(services =>
        {
            // Remove Npgsql DbContext registrations and replace with EF Core InMemory
            services.RemoveAll<DbContextOptions<AppDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
            services.RemoveAll<AppDbContext>();

            services.AddDbContext<AppDbContext>(options =>
                options.UseInMemoryDatabase(_databaseName));

            // Replace external service ports with deterministic in-memory test doubles
            services.RemoveAll<ICacheService>();
            services.AddSingleton<ICacheService>(CacheService);

            services.RemoveAll<IEmailService>();
            services.AddSingleton<IEmailService>(EmailService);

            services.RemoveAll<IRateLimitService>();
            services.AddSingleton<IRateLimitService>(RateLimitService);

            services.RemoveAll<IAiServiceClient>();
            services.AddSingleton<IAiServiceClient>(AiServiceClient);

            services.RemoveAll<IStorageService>();
            services.AddSingleton<IStorageService>(StorageService);

            services.RemoveAll<IGoogleIdentityTokenValidator>();
            services.AddSingleton<IGoogleIdentityTokenValidator>(GoogleValidator);
        });
    }

    public async Task EnsureRolesSeededAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var requiredRoles = new[] { "User", "Lawyer", "Admin" };
        foreach (var roleName in requiredRoles)
        {
            var exists = await dbContext.Roles.AnyAsync(r => r.Name == roleName);
            if (!exists)
            {
                dbContext.Roles.Add(new RoleDataModel
                {
                    Id = Guid.CreateVersion7(),
                    Name = roleName
                });
            }
        }

        await dbContext.SaveChangesAsync();
    }

    public async Task<UserDataModel> SeedUserAsync(
        string email,
        string password,
        string fullName,
        string roleName = "User",
        bool isActive = true)
    {
        await EnsureRolesSeededAsync();

        await using var scope = Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var passwordHasher = scope.ServiceProvider.GetRequiredService<IPasswordHashingService>();

        var role = await dbContext.Roles.FirstAsync(r => r.Name == roleName);
        var user = new UserDataModel
        {
            Id = Guid.CreateVersion7(),
            RoleId = role.Id,
            Email = email,
            FullName = fullName,
            PasswordHash = passwordHasher.HashPassword(password),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeletedAt = isActive ? null : DateTimeOffset.UtcNow
        };

        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync();
        return user;
    }

    public async Task<HttpClient> CreateAuthenticatedClientAsync(string email, string password)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true
        });

        var response = await client.PostAsJsonAsync("/api/auth/login", new LoginApiRequest(email, password));
        response.EnsureSuccessStatusCode();
        return client;
    }
}
