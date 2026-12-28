using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Infrastructure.Analytics;
using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Infrastructure.Ingest;
using Eighty80.Infrastructure.Jobs;
using Eighty80.Infrastructure.Outbox;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Infrastructure.Security;
using Eighty80.Infrastructure.Streaming;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using RecurPixel.Notify;
using RecurPixel.Notify.Dashboard.EfCore;

namespace Eighty80.Infrastructure.DependencyInjection;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddEighty80Infrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        EditionOptions editionOptions,
        SecretProtectorOptions secretProtectorOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(editionOptions);
        ArgumentNullException.ThrowIfNull(secretProtectorOptions);

        var connectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("ConnectionStrings:Default is required.");

        services.AddSingleton(TimeProvider.System);
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));

        services.AddSingleton(secretProtectorOptions);
        services.AddSingleton<ISecretProtector, AesGcmSecretProtector>();

        services.AddSingleton<DailyPartitionManager>();
        services.AddHostedService<PartitionStartupHostedService>();

        // Phase 2: Ingest, HMAC, PII Scrubbing & Atomic Quota
        services.AddSingleton<IngestTokenNegativeCache>();
        services.AddSingleton<IPresetHmacVerifier, PresetHmacVerifier>();
        services.AddSingleton<IPiiScrubber, PiiScrubber>();
        services.AddSingleton<IQuotaService, PostgresQuotaService>();

        // Phase 2: Decision AI engines (zero vendor SDKs) & Circuit Breaker
        services.Configure<DecisionAiOptions>(opts =>
        {
            opts.DefaultProvider = configuration["EIGHTY80_AI_DEFAULT_PROVIDER"] ?? "rules";
            opts.CloudflareAccountId = configuration["EIGHTY80_CF_ACCOUNT_ID"];
            opts.CloudflareApiToken = configuration["EIGHTY80_CF_API_TOKEN"];
            opts.CloudflareBaseUrl = configuration["EIGHTY80_CF_BASE_URL"] ?? opts.CloudflareBaseUrl;
            opts.JevApiKey = configuration["EIGHTY80_JEV_API_KEY"];
            opts.JevModel = configuration["EIGHTY80_JEV_MODEL"] ?? opts.JevModel;
            opts.JevBaseUrl = configuration["EIGHTY80_JEV_BASE_URL"] ?? opts.JevBaseUrl;
            opts.OllamaBaseUrl = configuration["EIGHTY80_OLLAMA_BASE_URL"] ?? opts.OllamaBaseUrl;
            opts.OllamaModel = configuration["EIGHTY80_OLLAMA_MODEL"] ?? opts.OllamaModel;
        });

        services.AddHttpClient<ClefFlashDecisionEngine>(client =>
        {
            client.Timeout = ClefFlashDecisionEngine.DefaultTimeout;
        });
        services.AddHttpClient<JevDecisionEngine>(client =>
        {
            client.Timeout = JevDecisionEngine.DefaultTimeout;
        });
        services.AddHttpClient<OpenAiCompatDecisionEngine>(OpenAiCompatDecisionEngine.HttpClientName, client =>
        {
            client.Timeout = OpenAiCompatDecisionEngine.DefaultTimeout;
        })
        .ConfigureRecurPixelSsrfGuard(
            allowPrivateNetworks: editionOptions.IsSelfHosted,
            allowCloudMetadata: false);

        services.AddHttpClient<OllamaDecisionEngine>(client =>
        {
            client.Timeout = OllamaDecisionEngine.DefaultTimeout;
        });

        services.AddSingleton<RulesDecisionEngine>();
        services.AddSingleton<IDecisionEngine>(sp => sp.GetRequiredService<RulesDecisionEngine>());
        services.AddTransient<IDecisionEngine>(sp => sp.GetRequiredService<ClefFlashDecisionEngine>());
        services.AddTransient<IDecisionEngine>(sp => sp.GetRequiredService<JevDecisionEngine>());
        services.AddTransient<IDecisionEngine>(sp => sp.GetRequiredService<OpenAiCompatDecisionEngine>());
        services.AddTransient<IDecisionEngine>(sp => sp.GetRequiredService<OllamaDecisionEngine>());
        services.AddTransient<IDecisionEngineResolver, DecisionEngineResolver>();
        services.AddSingleton<DecisionCircuitBreaker>();

        // Phase 2: Outbox Worker, Burst Summarizer, Destination Dispatcher & Batch Analytics
        services.Configure<OutboxWorkerOptions>(_ => { });
        services.AddSingleton<IOutboxEnqueuer, PostgresOutboxEnqueuer>();
        services.AddSingleton<IEventStreamBroadcaster, EventStreamBroadcaster>();
        services.AddSingleton<BurstFloodSummarizer>();
        services.AddSingleton<DestinationDispatcher>();
        services.AddSingleton<IAnalyticsCollector, BatchAnalyticsCollector>();

        services.AddSingleton<PostgresOutboxWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<PostgresOutboxWorker>());
        services.AddHostedService<BurstDigestHostedService>();
        services.AddHostedService<AnalyticsFlushHostedService>();

        // Quartz.NET with RAMJobStore (default — zero QRTZ_* tables required)
        services.AddQuartz(q =>
        {
            q.AddJob<DailyPartitionMaintenanceJob>(opts => opts.WithIdentity(DailyPartitionMaintenanceJob.Key));
            q.AddTrigger(opts => opts
                .ForJob(DailyPartitionMaintenanceJob.Key)
                .WithIdentity("daily-partition-maintenance-trigger", "eighty80")
                .WithCronSchedule("0 5 0 * * ?", cron => cron.InTimeZone(TimeZoneInfo.Utc)));

            q.AddJob<StuckOutboxReaperJob>(opts => opts.WithIdentity(StuckOutboxReaperJob.Key));
            q.AddTrigger(opts => opts
                .ForJob(StuckOutboxReaperJob.Key)
                .WithIdentity("stuck-outbox-reaper-trigger", "eighty80")
                .WithSimpleSchedule(s => s.WithIntervalInSeconds(60).RepeatForever()));
        });
        services.AddQuartzHostedService(opts => opts.WaitForJobsToComplete = true);

        // RecurPixel.Notify v0.4.0 — dynamic parameterless registration (zero static credentials)
        services.AddRecurPixelNotify(_ => { }, _ => { });
        services.AddWebhookChannel();
        services.AddSlackChannel();
        services.AddDiscordChannel();
        services.AddTeamsChannel();
        services.AddTelegramChannel();
        services.AddGoogleChatChannel();
        services.AddPagerDutyChannel();
        services.AddNtfyChannel();
        services.AddPushoverChannel();

        services.AddNotifyDashboard(options =>
        {
            options.RoutePrefix = "admin/notify";
            options.PageTitle = "8080.sh — Notifications";
            options.PolicyName = "Admin";
        });
        services.AddNotifyDashboardEfCore<AppDbContext>();

        return services;
    }
}
