using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Eighty80.Infrastructure.Jobs;

/// <summary>
/// Purges expired anonymous endpoints (expires_at &lt; now()) along with matching rows
/// in partitioned event_payloads. Runs hourly in Cloud edition.
/// </summary>
[DisallowConcurrentExecution]
public sealed class ExpiredEndpointPurgeJob(
    IServiceScopeFactory scopeFactory,
    ILogger<ExpiredEndpointPurgeJob> logger) : IJob
{
    public static readonly JobKey Key = new("expired-endpoint-purge", "eighty80");

    public Task Execute(IJobExecutionContext context) =>
        PurgeExpiredAsync(context.CancellationToken);

    public async Task<int> PurgeExpiredAsync(CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Delete payloads from partitioned event_payloads first (no inbound FK from events)
        await db.Database.ExecuteSqlRawAsync(
            """
            DELETE FROM event_payloads
            WHERE event_id IN (
                SELECT ev.id
                FROM events ev
                JOIN endpoints ep ON ep.id = ev.endpoint_id
                WHERE ep.expires_at IS NOT NULL
                  AND ep.expires_at < now()
            );
            """,
            ct);

        var deletedEndpoints = await db.Database.ExecuteSqlRawAsync(
            """
            DELETE FROM endpoints
            WHERE expires_at IS NOT NULL
              AND expires_at < now();
            """,
            ct);

        await tx.CommitAsync(ct);

        if (deletedEndpoints > 0)
        {
            logger.LogInformation("Purged {Count} expired anonymous endpoint(s).", deletedEndpoints);
        }

        return deletedEndpoints;
    }
}
