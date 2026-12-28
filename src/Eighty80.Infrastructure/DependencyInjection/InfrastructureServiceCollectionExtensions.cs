using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Infrastructure.Jobs;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Infrastructure.Security;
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

        // Quartz.NET with RAMJobStore (default — zero QRTZ_* tables required)
        services.AddQuartz(q =>
        {
            q.AddJob<DailyPartitionMaintenanceJob>(opts => opts.WithIdentity(DailyPartitionMaintenanceJob.Key));
            q.AddTrigger(opts => opts
                .ForJob(DailyPartitionMaintenanceJob.Key)
                .WithIdentity("daily-partition-maintenance-trigger", "eighty80")
                .WithCronSchedule("0 5 0 * * ?", cron => cron.InTimeZone(TimeZoneInfo.Utc)));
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
