using System.Data;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using RecurPixel.Notify;

namespace Eighty80.Infrastructure.Outbox;

public sealed record ClaimedOutboxJob(
    Guid Id,
    Guid DeliveryId,
    string JobType,
    Guid? EndpointId,
    Guid? EventId,
    Guid? DestinationId,
    int Attempts,
    int MaxAttempts);

/// <summary>
/// Short-tx SKIP LOCKED outbox worker. Claims batches in a brief DB statement
/// and NEVER holds database row locks across outbound HTTP calls.
/// </summary>
public sealed class PostgresOutboxWorker(
    IServiceScopeFactory scopeFactory,
    IDecisionEngineResolver engineResolver,
    DecisionCircuitBreaker circuitBreaker,
    DailyAiTokenBudget dailyAiBudget,
    BurstFloodSummarizer burstSummarizer,
    DestinationDispatcher destinationDispatcher,
    IOutboxEnqueuer outboxEnqueuer,
    IAnalyticsCollector analyticsCollector,
    IEventStreamBroadcaster broadcaster,
    IOptions<OutboxWorkerOptions> options,
    TimeProvider timeProvider,
    ILogger<PostgresOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pollDelay = TimeSpan.FromMilliseconds(Math.Max(50, options.Value.PollIntervalMs));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessNextBatchAsync(stoppingToken);
                if (processed == 0)
                {
                    await Task.Delay(pollDelay, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error in PostgresOutboxWorker poll loop.");
                await Task.Delay(pollDelay, stoppingToken);
            }
        }
    }

    public async Task<int> ProcessNextBatchAsync(CancellationToken ct = default)
    {
        var batch = await ClaimBatchAsync(options.Value.BatchSize, ct);
        foreach (var job in batch)
        {
            await ProcessJobAsync(job, ct);
        }

        return batch.Count;
    }

    public async Task<IReadOnlyList<ClaimedOutboxJob>> ClaimBatchAsync(int batchSize, CancellationToken ct = default)
    {
        var lockSeconds = Math.Max(5, options.Value.LockDurationSeconds);
        var results = new List<ClaimedOutboxJob>(batchSize);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose)
        {
            await conn.OpenAsync(ct);
        }

        try
        {
            await using var cmd = new NpgsqlCommand(
                """
                UPDATE outbox_jobs
                SET status = 'processing',
                    locked_until = now() + make_interval(secs => @lockSeconds),
                    attempts = attempts + 1
                WHERE id IN (
                    SELECT id
                    FROM outbox_jobs
                    WHERE status = 'queued'
                      AND next_run_at <= now()
                    ORDER BY next_run_at
                    FOR UPDATE SKIP LOCKED
                    LIMIT @batchSize
                )
                RETURNING id, delivery_id, job_type, endpoint_id, event_id, destination_id, attempts, max_attempts;
                """,
                conn);

            cmd.Parameters.AddWithValue("lockSeconds", lockSeconds);
            cmd.Parameters.AddWithValue("batchSize", batchSize);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                results.Add(new ClaimedOutboxJob(
                    Id: reader.GetGuid(0),
                    DeliveryId: reader.GetGuid(1),
                    JobType: reader.GetString(2),
                    EndpointId: reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    EventId: reader.IsDBNull(4) ? null : reader.GetGuid(4),
                    DestinationId: reader.IsDBNull(5) ? null : reader.GetGuid(5),
                    Attempts: reader.GetInt32(6),
                    MaxAttempts: reader.GetInt32(7)));
            }
        }
        finally
        {
            if (shouldClose)
            {
                await conn.CloseAsync();
            }
        }

        return results;
    }

    public Task ProcessClaimedJobAsync(ClaimedOutboxJob job, CancellationToken ct = default) =>
        ProcessJobAsync(job, ct);

    private async Task ProcessJobAsync(ClaimedOutboxJob job, CancellationToken ct)
    {
        try
        {
            switch (job.JobType)
            {
                case "score_event":
                    await HandleScoreEventAsync(job, ct);
                    break;
                case "deliver_notification":
                    await HandleDeliverNotificationAsync(job, ct);
                    break;
                case "burst_digest":
                    await HandleBurstDigestAsync(job, ct);
                    break;
                default:
                    await MarkDlqAsync(job.Id, $"Unknown job_type '{job.JobType}'.", null, ct);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error processing outbox job {JobId} ({JobType}).", job.Id, job.JobType);
            await RequeueOrDlqAsync(job, ex.Message, null, retryAfter: null, ct);
        }
    }

    private async Task HandleScoreEventAsync(ClaimedOutboxJob job, CancellationToken ct)
    {
        if (job.EndpointId is null || job.EventId is null)
        {
            await MarkDlqAsync(job.Id, "score_event missing endpoint_id or event_id.", null, ct);
            return;
        }

        Endpoint? endpoint;
        WebhookEvent? webhookEvent;
        EventPayload? payload;
        EndpointRule? rule;
        List<Guid> enabledDestIds;

        // Short read scope — closed before any outbound AI HTTP call
        await using (var readScope = scopeFactory.CreateAsyncScope())
        {
            var db = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
            endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(x => x.Id == job.EndpointId.Value, ct);
            webhookEvent = await db.Events.AsNoTracking().SingleOrDefaultAsync(x => x.Id == job.EventId.Value, ct);
            if (endpoint is null || webhookEvent is null)
            {
                await MarkDoneAsync(job.Id, ct);
                return;
            }

            payload = await db.EventPayloads.AsNoTracking()
                .Where(x => x.EventId == webhookEvent.Id)
                .OrderByDescending(x => x.ReceivedAt)
                .FirstOrDefaultAsync(ct);

            rule = await db.EndpointRules.AsNoTracking()
                .SingleOrDefaultAsync(x => x.EndpointId == endpoint.Id && x.Version == webhookEvent.RuleVersion, ct);

            enabledDestIds = await db.Destinations.AsNoTracking()
                .Where(x => x.EndpointId == endpoint.Id && x.Enabled)
                .Select(x => x.Id)
                .ToListAsync(ct);
        }

        var engine = engineResolver.Resolve(endpoint.AiProvider);
        var ruleText = rule?.RuleText ?? string.Empty;
        var cleanedJson = payload?.CleanedPayload ?? "{}";
        var providerKey = engine.ProviderKey;

        ProviderCredentials? byok = null;
        if (!string.IsNullOrWhiteSpace(endpoint.AiEndpointUrl) || endpoint.AiApiKeyEnc is not null)
        {
            await using var secScope = scopeFactory.CreateAsyncScope();
            var protector = secScope.ServiceProvider.GetRequiredService<ISecretProtector>();
            var apiKey = endpoint.AiApiKeyEnc is { Length: > 0 }
                ? protector.UnprotectString(endpoint.AiApiKeyEnc, "endpoints", endpoint.Id, "ai_api_key_enc")
                : null;
            byok = new ProviderCredentials(endpoint.AiEndpointUrl, endpoint.AiModel, apiKey);
        }

        var isByok = byok is not null || providerKey.Equals(OpenAiCompatDecisionEngine.Key, StringComparison.OrdinalIgnoreCase);
        var isManaged = DailyAiTokenBudget.IsManagedProvider(providerKey, isByok);
        var breakerKey = DecisionCircuitBreaker.GetBreakerKey(providerKey, endpoint.Id, isByok);

        float? score = null;
        int? decisionMs = null;
        int? tokensIn = null;
        EventRoute route;
        bool recoveredFromOpen = false;
        string aiProviderUsed = providerKey;

        if (isManaged && !dailyAiBudget.HasBudget())
        {
            logger.LogWarning("Daily managed AI token budget reached; routing event {EventId} in degraded mode.", webhookEvent.Id);
            route = circuitBreaker.TryAllowDegradedUnscored(endpoint.Id)
                ? EventRoute.Unscored
                : EventRoute.Held;
        }
        else if (!circuitBreaker.TryAcquireCall(breakerKey, out _))
        {
            route = circuitBreaker.TryAllowDegradedUnscored(endpoint.Id)
                ? EventRoute.Unscored
                : EventRoute.Held;
        }
        else
        {
            var result = await engine.ScoreAsync(
                new DecisionRequest(ruleText, cleanedJson, endpoint.SourcePreset.ToString().ToLowerInvariant()),
                byok,
                ct);

            decisionMs = result.LatencyMs;
            tokensIn = result.TokensIn;
            aiProviderUsed = result.ModelId;
            if (isManaged)
            {
                dailyAiBudget.RecordTokens(result.TokensIn);
            }

            if (result.Degraded || result.Score is null)
            {
                circuitBreaker.RecordFailure(breakerKey);
                route = circuitBreaker.TryAllowDegradedUnscored(endpoint.Id)
                    ? EventRoute.Unscored
                    : EventRoute.Held;
            }
            else
            {
                circuitBreaker.RecordSuccess(breakerKey, out recoveredFromOpen);
                score = result.Score.Value;
                route = score.Value >= endpoint.Threshold
                    ? EventRoute.Forwarded
                    : score.Value >= endpoint.ReviewFloor
                        ? EventRoute.Review
                        : EventRoute.Quarantined;
            }
        }

        var now = timeProvider.GetUtcNow();

        // Short write scope to update event and mark job done
        await using (var writeScope = scopeFactory.CreateAsyncScope())
        {
            var db = writeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Events
                .Where(x => x.Id == webhookEvent.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Score, score)
                    .SetProperty(e => e.Route, route)
                    .SetProperty(e => e.DecisionMs, decisionMs)
                    .SetProperty(e => e.TokensIn, tokensIn)
                    .SetProperty(e => e.AiProviderUsed, aiProviderUsed)
                    .SetProperty(e => e.UpdatedAt, now),
                    ct);
        }

        analyticsCollector.Record(new AnalyticsSample(
            endpoint.Id,
            webhookEvent.ReceivedAt,
            route,
            score,
            decisionMs,
            IncrementTotalIn: true));

        broadcaster.Publish(new EventStreamMessage(
            webhookEvent.Id,
            endpoint.Id,
            webhookEvent.SourceLabel,
            route,
            score,
            webhookEvent.ReceivedAt));

        if (route is EventRoute.Forwarded or EventRoute.Unscored && enabledDestIds.Count > 0)
        {
            if (burstSummarizer.TryAllowImmediate(endpoint.Id, endpoint.MaxAlertsPerMin, webhookEvent.SourceLabel))
            {
                foreach (var destId in enabledDestIds)
                {
                    await outboxEnqueuer.EnqueueDeliveryAsync(endpoint.Id, webhookEvent.Id, destId, ct);
                }
            }
        }

        if (recoveredFromOpen)
        {
            var summaries = circuitBreaker.DrainRecoverySummaries(onlyEndpointId: isByok ? endpoint.Id : null);
            foreach (var summary in summaries)
            {
                var recoveryJobId = await outboxEnqueuer.EnqueueBurstDigestAsync(summary.EndpointId, ct: ct);
                burstSummarizer.StoreDigest(
                    recoveryJobId,
                    new BurstDigestSummary(
                        summary.EndpointId,
                        summary.UnscoredForwarded + summary.HeldSuppressed,
                        new Dictionary<string, int>(),
                        now,
                        now,
                        IsRecoverySummary: true,
                        UnscoredCount: summary.UnscoredForwarded,
                        HeldCount: summary.HeldSuppressed));
            }
        }

        await MarkDoneAsync(job.Id, ct);
    }

    private async Task HandleDeliverNotificationAsync(ClaimedOutboxJob job, CancellationToken ct)
    {
        if (job.EndpointId is null || job.EventId is null || job.DestinationId is null)
        {
            await MarkDlqAsync(job.Id, "deliver_notification missing required foreign keys.", null, ct);
            return;
        }

        Endpoint? endpoint;
        WebhookEvent? webhookEvent;
        EventPayload? payload;
        Destination? destination;

        // Short read scope — closed before outbound HTTP call
        await using (var readScope = scopeFactory.CreateAsyncScope())
        {
            var db = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
            destination = await db.Destinations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == job.DestinationId.Value, ct);
            if (destination is null || !destination.Enabled)
            {
                await MarkDoneAsync(job.Id, ct);
                return;
            }

            endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(x => x.Id == job.EndpointId.Value, ct);
            webhookEvent = await db.Events.AsNoTracking().SingleOrDefaultAsync(x => x.Id == job.EventId.Value, ct);
            if (endpoint is null || webhookEvent is null)
            {
                await MarkDoneAsync(job.Id, ct);
                return;
            }

            payload = await db.EventPayloads.AsNoTracking()
                .Where(x => x.EventId == webhookEvent.Id)
                .OrderByDescending(x => x.ReceivedAt)
                .FirstOrDefaultAsync(ct);
        }

        var alert = AlertFormatter.FormatEventAlert(endpoint, webhookEvent, payload?.CleanedPayload ?? "{}");
        var result = await destinationDispatcher.DispatchAsync(destination, job.DeliveryId, alert, ct);

        if (result.Success)
        {
            await ResetDestinationFailuresAsync(destination.Id, ct);
            await MarkDoneAsync(job.Id, ct);
            return;
        }

        var failureKind = result.FailureKind ?? FailureKind.Unknown;
        var errorMessage = result.Error ?? "Notification delivery failed.";

        if (failureKind is FailureKind.Terminal or FailureKind.InvalidPayload)
        {
            await MarkDlqAsync(job.Id, errorMessage, result.StatusCode, ct);
            analyticsCollector.RecordDeliveryFailure(endpoint.Id, timeProvider.GetUtcNow());
            await RecordTerminalFailureAndMaybePauseAsync(destination.Id, errorMessage, result.StatusCode, ct);
            return;
        }

        await RequeueOrDlqAsync(job, errorMessage, result.StatusCode, result.RetryAfter, ct);
    }

    private async Task HandleBurstDigestAsync(ClaimedOutboxJob job, CancellationToken ct)
    {
        if (job.EndpointId is null)
        {
            await MarkDoneAsync(job.Id, ct);
            return;
        }

        if (!burstSummarizer.TryTakeDigest(job.Id, out var digest))
        {
            await MarkDoneAsync(job.Id, ct);
            return;
        }

        List<Destination> destinations;
        await using (var readScope = scopeFactory.CreateAsyncScope())
        {
            var db = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
            destinations = await db.Destinations.AsNoTracking()
                .Where(x => x.EndpointId == job.EndpointId.Value && x.Enabled)
                .Where(x => job.DestinationId == null || x.Id == job.DestinationId.Value)
                .ToListAsync(ct);
        }

        var alert = AlertFormatter.FormatDigestAlert(digest);
        foreach (var dest in destinations)
        {
            var deliveryId = Guid.CreateVersion7();
            var result = await destinationDispatcher.DispatchAsync(dest, deliveryId, alert, ct);
            if (!result.Success && (result.FailureKind is FailureKind.Terminal or FailureKind.InvalidPayload))
            {
                analyticsCollector.RecordDeliveryFailure(job.EndpointId.Value, timeProvider.GetUtcNow());
                await RecordTerminalFailureAndMaybePauseAsync(dest.Id, result.Error ?? "Digest delivery failed.", result.StatusCode, ct);
            }
        }

        await MarkDoneAsync(job.Id, ct);
    }

    private async Task ResetDestinationFailuresAsync(Guid destinationId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Destinations
            .Where(x => x.Id == destinationId && x.ConsecutiveFailures > 0)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ConsecutiveFailures, 0), ct);
    }

    private async Task RecordTerminalFailureAndMaybePauseAsync(
        Guid destinationId,
        string errorMessage,
        int? statusCode,
        CancellationToken ct)
    {
        var threshold = Math.Max(1, options.Value.TerminalFailureDisableThreshold);
        var reason = statusCode.HasValue
            ? $"Auto-paused after {threshold} consecutive terminal failures (last HTTP {statusCode.Value}): {Truncate(errorMessage, 200)}"
            : $"Auto-paused after {threshold} consecutive terminal failures: {Truncate(errorMessage, 200)}";
        var now = timeProvider.GetUtcNow();

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             UPDATE destinations
             SET consecutive_failures = consecutive_failures + 1,
                 enabled = CASE WHEN consecutive_failures + 1 >= {threshold} THEN FALSE ELSE enabled END,
                 disabled_at = CASE WHEN consecutive_failures + 1 >= {threshold} AND disabled_at IS NULL THEN {now} ELSE disabled_at END,
                 disabled_reason = CASE WHEN consecutive_failures + 1 >= {threshold} THEN {reason} ELSE disabled_reason END
             WHERE id = {destinationId};
             """,
            ct);
    }

    private async Task MarkDoneAsync(Guid jobId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.OutboxJobs
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, OutboxStatus.Done)
                .SetProperty(j => j.LockedUntil, (DateTimeOffset?)null),
                ct);
    }

    private async Task MarkDlqAsync(Guid jobId, string error, int? httpCode, CancellationToken ct)
    {
        var truncated = Truncate(error, 1000);
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.OutboxJobs
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, OutboxStatus.Dlq)
                .SetProperty(j => j.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(j => j.LastError, truncated)
                .SetProperty(j => j.LastHttpCode, httpCode),
                ct);
    }

    private async Task RequeueOrDlqAsync(
        ClaimedOutboxJob job,
        string error,
        int? httpCode,
        TimeSpan? retryAfter,
        CancellationToken ct)
    {
        if (job.Attempts >= job.MaxAttempts)
        {
            await MarkDlqAsync(job.Id, error, httpCode, ct);
            if (job.JobType == "deliver_notification" && job.EndpointId.HasValue)
            {
                analyticsCollector.RecordDeliveryFailure(job.EndpointId.Value, timeProvider.GetUtcNow());
            }

            return;
        }

        var schedule = options.Value.BackoffScheduleSeconds;
        var idx = Math.Clamp(job.Attempts - 1, 0, Math.Max(0, schedule.Length - 1));
        var fallbackDelay = schedule.Length > 0 ? TimeSpan.FromSeconds(schedule[idx]) : TimeSpan.FromSeconds(5);
        var delay = retryAfter is { TotalSeconds: > 0 } ? retryAfter.Value : fallbackDelay;
        var nextRunAt = timeProvider.GetUtcNow() + delay;
        var truncated = Truncate(error, 1000);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.OutboxJobs
            .Where(x => x.Id == job.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, OutboxStatus.Queued)
                .SetProperty(j => j.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(j => j.NextRunAt, nextRunAt)
                .SetProperty(j => j.LastError, truncated)
                .SetProperty(j => j.LastHttpCode, httpCode),
                ct);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
