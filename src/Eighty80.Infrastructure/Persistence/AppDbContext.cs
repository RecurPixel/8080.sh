using Eighty80.Domain.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using RecurPixel.Notify;
using RecurPixel.Notify.Dashboard.EfCore;

namespace Eighty80.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<AccountUsageMonthly> AccountUsageMonthly => Set<AccountUsageMonthly>();
    public DbSet<PaddleWebhookEvent> PaddleWebhookEvents => Set<PaddleWebhookEvent>();
    public DbSet<Endpoint> Endpoints => Set<Endpoint>();
    public DbSet<EndpointRule> EndpointRules => Set<EndpointRule>();
    public DbSet<Destination> Destinations => Set<Destination>();
    public DbSet<WebhookEvent> Events => Set<WebhookEvent>();
    public DbSet<EventPayload> EventPayloads => Set<EventPayload>();
    public DbSet<OutboxJob> OutboxJobs => Set<OutboxJob>();
    public DbSet<AnalyticsHourly> AnalyticsHourly => Set<AnalyticsHourly>();

    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<NotificationLog> NotificationLogs => Set<NotificationLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
        modelBuilder.AddNotifyDashboard();
    }
}
