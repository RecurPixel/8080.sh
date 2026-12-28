using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Eighty80.Infrastructure.Jobs;

/// <summary>
/// Reclaims stuck outbox_jobs rows left in 'processing' after locked_until has expired.
/// </summary>
[DisallowConcurrentExecution]
public sealed class StuckOutboxReaperJob(
    IServiceScopeFactory scopeFactory,
    ILogger<StuckOutboxReaperJob> logger) : IJob
{
    public static readonly JobKey Key = new("stuck-outbox-reaper", "eighty80");

    public async Task Execute(IJobExecutionContext context)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var reclaimed = await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE outbox_jobs
            SET status = CASE WHEN attempts >= max_attempts THEN 'dlq' ELSE 'queued' END,
                locked_until = NULL,
                last_error = COALESCE(last_error, 'Reclaimed by StuckOutboxReaperJob after lock expired')
            WHERE status = 'processing'
              AND locked_until < now();
            """,
            context.CancellationToken);

        if (reclaimed > 0)
        {
            logger.LogWarning("Reclaimed {Count} stuck outbox_jobs rows.", reclaimed);
        }
    }
}
