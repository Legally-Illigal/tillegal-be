using System.Net;
using System.Security.Claims;
using System.Text;
using MapsterMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Tillegal.Api.OpenAPI;
using Tillegal.Api.Options;
using Tillegal.Api.Services;
using Tillegal.Application.Common.Interfaces;
using Tillegal.Domain.Interfaces.Repositories;

namespace Tillegal.Api;

public static class DependencyInjection
{
    public const string DefaultCorsPolicyName = "DefaultCorsPolicy";

    public static IServiceCollection AddApi(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;

            var knownProxies = configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>();
            if (knownProxies is null)
            {
                return;
            }

            foreach (var proxy in knownProxies)
            {
                if (!IPAddress.TryParse(proxy, out var address))
                {
                    throw new InvalidOperationException(
                        $"Invalid reverse proxy IP '{proxy}' in 'ReverseProxy:KnownProxies'. Configure trusted proxy IP addresses only.");
                }

                options.KnownProxies.Add(address);
            }
        });

        services.AddCors(options =>
        {
            options.AddPolicy(DefaultCorsPolicyName, policy =>
            {
                var allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
                    ?? ["http://localhost:3000", "http://localhost:5173", "http://localhost:4200"];

                if (allowedOrigins.Contains("*"))
                {
                    policy.AllowAnyOrigin()
                        .AllowAnyHeader()
                        .AllowAnyMethod();
                }
                else
                {
                    policy.WithOrigins(allowedOrigins)
                        .AllowAnyHeader()
                        .AllowAnyMethod()
                        .AllowCredentials();
                }
            });
        });

        services.AddControllers();
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen();
        services.ConfigureOptions<SwaggerConfigureOptions>();
        services.AddMemoryCache();

        services.AddOptions<RateLimitingOptions>()
            .Bind(configuration.GetSection(RateLimitingOptions.SectionName));

        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName));

        var jwtOptions = configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
        var signingKey = !string.IsNullOrWhiteSpace(jwtOptions.SigningKey)
            ? jwtOptions.SigningKey
            : "TillegalDefaultDevelopmentSecretKeyMustBe32BytesLong!";
        var keyBytes = Encoding.UTF8.GetBytes(signingKey);

        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            options.RequireHttpsMetadata = false;
            options.SaveToken = true;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(keyBytes),
                ValidateIssuer = !string.IsNullOrWhiteSpace(jwtOptions.Issuer),
                ValidIssuer = string.IsNullOrWhiteSpace(jwtOptions.Issuer) ? null : jwtOptions.Issuer,
                ValidateAudience = !string.IsNullOrWhiteSpace(jwtOptions.Audience),
                ValidAudience = string.IsNullOrWhiteSpace(jwtOptions.Audience) ? null : jwtOptions.Audience,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30)
            };
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    if (string.IsNullOrEmpty(context.Token) &&
                        context.Request.Cookies.TryGetValue("access_token", out var token) &&
                        !string.IsNullOrWhiteSpace(token))
                    {
                        context.Token = token;
                    }

                    return Task.CompletedTask;
                },
                OnTokenValidated = async context =>
                {
                    var userIdStr = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier)
                        ?? context.Principal?.FindFirstValue("sub");

                    if (!Guid.TryParse(userIdStr, out var userId))
                    {
                        context.Fail("Invalid user identifier in token.");
                        return;
                    }

                    var memoryCache = context.HttpContext.RequestServices.GetService<IMemoryCache>();
                    var cacheKey = $"user_active_status_{userId}";

                    if (memoryCache is not null && memoryCache.TryGetValue<bool>(cacheKey, out var isCachedActive))
                    {
                        if (!isCachedActive)
                        {
                            context.Fail("User account has been deactivated or does not exist.");
                        }
                        return;
                    }

                    try
                    {
                        var userRepository = context.HttpContext.RequestServices.GetRequiredService<IUserRepository>();
                        var user = await userRepository.GetByIdAsync(userId, context.HttpContext.RequestAborted);

                        if (user is null)
                        {
                            memoryCache?.Set(cacheKey, false, TimeSpan.FromSeconds(30));
                            context.Fail("User account does not exist.");
                            return;
                        }

                        if (!user.IsActive)
                        {
                            memoryCache?.Set(cacheKey, false, TimeSpan.FromSeconds(30));
                            context.Fail("User account has been deactivated.");
                            return;
                        }

                        memoryCache?.Set(cacheKey, true, TimeSpan.FromSeconds(60));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        // Transient datastore failure (e.g. remote Postgres hiccup) must not
                        // invalidate an otherwise valid token: the signature and lifetime have
                        // already been validated above. Failing here turns a blip into a 401,
                        // which force-logs the user out of the SPA. Fail open instead.
                    }
                }
            };
        });

        services.AddAuthorization();
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUserService, CurrentUserService>();

        services.AddSingleton<AuditLogQueue>();
        services.AddSingleton<IAuditLogService>(sp => sp.GetRequiredService<AuditLogQueue>());
        services.AddHostedService<AuditLogBackgroundService>();

        var mappingConfiguration = ApiMappingConfiguration.Create();
        services.Replace(ServiceDescriptor.Singleton(mappingConfiguration));
        services.Replace(ServiceDescriptor.Scoped<IMapper, ServiceMapper>());

        return services;
    }
}
