using Eighty80.Application.Options;
using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;

namespace Eighty80.Infrastructure.Jobs;

/// <summary>
/// Deletes aged event metadata rows in bounded batches (1,000 rows per batch)
/// to avoid long table locks or vacuum spikes.
/// </summary>
[DisallowConcurrentExecution]
public sealed class EventMetadataRetentionJob(
    IServiceScopeFactory scopeFactory,
    IOptions<EditionOptions> editionOptions,
    TimeProvider timeProvider,
    ILogger<EventMetadataRetentionJob> logger) : IJob
{
    public const int BatchSize = 1_000;
    public static readonly JobKey Key = new("event-metadata-retention", "eighty80");

    public Task Execute(IJobExecutionContext context) =>
        PurgeAgedEventsAsync(context.CancellationToken);

    public async Task<int> PurgeAgedEventsAsync(CancellationToken ct = default)
    {
        var retentionDays = Math.Max(1, editionOptions.Value.EventMetadataRetentionDays);
        var cutoff = timeProvider.GetUtcNow().AddDays(-retentionDays);
        var totalDeleted = 0;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        while (!ct.IsCancellationRequested)
        {
            var deleted = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 WITH doomed AS (
                     SELECT id
                     FROM events
                     WHERE received_at < {cutoff}
                     ORDER BY received_at
                     LIMIT {BatchSize}
                 )
                 DELETE FROM events
                 WHERE id IN (SELECT id FROM doomed);
                 """,
                ct);

            totalDeleted += deleted;
            if (deleted < BatchSize)
            {
                break;
            }
        }

        if (totalDeleted > 0)
        {
            logger.LogInformation(
                "Purged {Count} event metadata row(s) older than {RetentionDays} days.",
                totalDeleted,
                retentionDays);
        }

        return totalDeleted;
    }
}
