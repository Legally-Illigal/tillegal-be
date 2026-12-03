using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using Tillegal.Application.Common.Interfaces;
using Tillegal.Infrastructure.ExternalServices.Auth;
using Tillegal.Infrastructure.ExternalServices.Cache;
using Tillegal.Infrastructure.ExternalServices.Jobs;
using Tillegal.Infrastructure.ExternalServices.Mail;
using Tillegal.Infrastructure.ExternalServices.RateLimiting;
using Tillegal.Infrastructure.ExternalServices.Storage;
using Tillegal.Infrastructure.ExternalServices.Ai;
using Tillegal.Infrastructure.Logging;
using Tillegal.Infrastructure.SystemServices;

namespace Tillegal.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddSingleton<IDateTimeProvider, DateTimeProvider>();
        services.AddSingleton<IPasswordHashingService, PasswordHashingService>();
        services.AddScoped<IGoogleIdentityTokenValidator, GoogleIdentityTokenValidator>();
        services.AddSingleton<IJwtTokenGenerator, JwtTokenGenerator>();
        services.AddSingleton<CorrelationIdGenerator>();
        services.AddTransient<LoggingHandler>();
        services.AddHttpClient<ICacheService, UpstashRedisCacheService>()
            .AddHttpMessageHandler<LoggingHandler>();
        services.AddHttpClient<IRateLimitService, UpstashRedisRateLimitService>()
            .AddHttpMessageHandler<LoggingHandler>();
        services.AddHttpClient<IEmailService, ResendEmailService>()
            .AddHttpMessageHandler<LoggingHandler>();
        services.AddHttpClient<IStorageService, SupabaseStorageService>()
            .AddHttpMessageHandler<LoggingHandler>();
        services.AddHttpClient<IAiServiceClient, AiServiceClient>()
            .AddHttpMessageHandler<LoggingHandler>();
        services.AddScoped<IDailyUpdateTask, DailyCrawlUpdateTask>();

        var timeZoneId = configuration["BackgroundJobs:TimeZone"] ?? "Asia/Ho_Chi_Minh";
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var dailyCrawlEnabled = bool.TryParse(configuration["BackgroundJobs:DailyCrawlEnabled"], out var enabled)
            ? enabled
            : true;
        services.AddQuartz(quartz =>
        {
            var jobKey = new JobKey("daily-update");
            if (!dailyCrawlEnabled)
            {
                // Crawl scheduling is disabled by configuration; register nothing so the
                // AI Service never receives automatic crawl dispatches.
                return;
            }
            quartz.AddJob<DailyUpdateJob>(options => options.WithIdentity(jobKey));
            quartz.AddTrigger(options => options
                .ForJob(jobKey)
                .WithIdentity("daily-update-at-midnight")
                .WithCronSchedule("0 0 0 * * ?", schedule => schedule.InTimeZone(timeZone)));
        });
        services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

        return services;
    }
}
