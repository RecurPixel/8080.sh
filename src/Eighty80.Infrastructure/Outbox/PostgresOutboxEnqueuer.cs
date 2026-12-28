using Eighty80.Application.Abstractions;
using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eighty80.Infrastructure.Outbox;

public sealed class PostgresOutboxEnqueuer(IServiceScopeFactory scopeFactory) : IOutboxEnqueuer
{
    public async Task<Guid> EnqueueScoreEventAsync(
        Guid endpointId,
        Guid eventId,
        CancellationToken ct = default)
    {
        var jobId = Guid.CreateVersion7();
        var deliveryId = Guid.CreateVersion7();

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO outbox_jobs (id, delivery_id, job_type, endpoint_id, event_id, status, attempts, max_attempts, next_run_at, created_at)
             VALUES ({jobId}, {deliveryId}, 'score_event', {endpointId}, {eventId}, 'queued', 0, 5, now(), now())
             ON CONFLICT (event_id) WHERE job_type = 'score_event' DO NOTHING;
             """,
            ct);

        return jobId;
    }

    public async Task<Guid> EnqueueDeliveryAsync(
        Guid endpointId,
        Guid eventId,
        Guid destinationId,
        CancellationToken ct = default)
    {
        var jobId = Guid.CreateVersion7();
        var deliveryId = Guid.CreateVersion7();

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO outbox_jobs (id, delivery_id, job_type, endpoint_id, event_id, destination_id, status, attempts, max_attempts, next_run_at, created_at)
             VALUES ({jobId}, {deliveryId}, 'deliver_notification', {endpointId}, {eventId}, {destinationId}, 'queued', 0, 5, now(), now())
             ON CONFLICT (event_id, destination_id) WHERE job_type = 'deliver_notification' DO NOTHING;
             """,
            ct);

        return jobId;
    }

    public async Task<Guid> EnqueueBurstDigestAsync(
        Guid endpointId,
        Guid? destinationId = null,
        CancellationToken ct = default)
    {
        var jobId = Guid.CreateVersion7();
        var deliveryId = Guid.CreateVersion7();

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO outbox_jobs (id, delivery_id, job_type, endpoint_id, destination_id, status, attempts, max_attempts, next_run_at, created_at)
             VALUES ({jobId}, {deliveryId}, 'burst_digest', {endpointId}, {destinationId}, 'queued', 0, 5, now(), now());
             """,
            ct);

        return jobId;
    }
}
