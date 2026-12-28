using System.Collections.Concurrent;
using System.Data;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Eighty80.Infrastructure.Analytics;

/// <summary>
/// In-memory hourly analytics aggregator that batch-UPSERTs into analytics_hourly
/// every 2s (via AnalyticsFlushHostedService) and on graceful shutdown.
/// </summary>
public sealed class BatchAnalyticsCollector(
    IServiceScopeFactory scopeFactory,
    ILogger<BatchAnalyticsCollector> logger) : IAnalyticsCollector
{
    private readonly ConcurrentDictionary<(Guid EndpointId, DateTimeOffset BucketHour), BucketDelta> _deltas = new();

    public void Record(AnalyticsSample sample)
    {
        var bucketHour = TruncateToUtcHour(sample.ReceivedAtUtc);
        var delta = _deltas.GetOrAdd((sample.EndpointId, bucketHour), _ => new BucketDelta());

        lock (delta.Sync)
        {
            if (sample.IncrementTotalIn)
            {
                delta.TotalIn++;

                switch (sample.Route)
                {
                    case EventRoute.Forwarded:
                        delta.ForwardedCnt++;
                        break;
                    case EventRoute.Review:
                        delta.ReviewCnt++;
                        break;
                    case EventRoute.Quarantined:
                        delta.QuarantinedCnt++;
                        break;
                    case EventRoute.Unscored:
                        delta.UnscoredCnt++;
                        break;
                }
            }

            if (sample.DeliveryFailed)
            {
                delta.FailedDeliveries++;
            }

            if (sample.FeedbackFalsePositive)
            {
                delta.FeedbackFp++;
            }

            if (sample.FeedbackFalseNegative)
            {
                delta.FeedbackFn++;
            }

            if (sample.Score.HasValue)
            {
                var bucketIdx = Math.Clamp((int)Math.Floor(sample.Score.Value * 10f), 0, 9);
                delta.ScoreBuckets[bucketIdx]++;
                delta.ScoredCnt++;
                delta.DecisionMsSum += Math.Max(0, sample.DecisionMs ?? 0);
            }
        }
    }

    public void RecordDeliveryFailure(Guid endpointId, DateTimeOffset occurredAtUtc)
    {
        var bucketHour = TruncateToUtcHour(occurredAtUtc);
        var delta = _deltas.GetOrAdd((endpointId, bucketHour), _ => new BucketDelta());
        lock (delta.Sync)
        {
            delta.FailedDeliveries++;
        }
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (_deltas.IsEmpty)
        {
            return;
        }

        var snapshot = new List<(Guid EndpointId, DateTimeOffset BucketHour, BucketSnapshot Data)>();
        foreach (var key in _deltas.Keys.ToList())
        {
            if (_deltas.TryRemove(key, out var delta))
            {
                snapshot.Add((key.EndpointId, key.BucketHour, delta.ToSnapshot()));
            }
        }

        if (snapshot.Count == 0)
        {
            return;
        }

        try
        {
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
                await using var tx = await conn.BeginTransactionAsync(ct);
                foreach (var (endpointId, bucketHour, d) in snapshot)
                {
                    await using var cmd = new NpgsqlCommand(
                        """
                        INSERT INTO analytics_hourly (
                            endpoint_id, bucket_hour, total_in, forwarded_cnt, review_cnt,
                            quarantined_cnt, unscored_cnt, failed_deliveries, feedback_fp,
                            feedback_fn, score_buckets, decision_ms_sum, scored_cnt
                        )
                        SELECT
                            @ep, @hour, @total, @fwd, @rev,
                            @quar, @unsc, @fail, @fp,
                            @fn, @buckets, @msSum, @scored
                        WHERE EXISTS (SELECT 1 FROM endpoints WHERE id = @ep)
                        ON CONFLICT (endpoint_id, bucket_hour) DO UPDATE SET
                            total_in = analytics_hourly.total_in + EXCLUDED.total_in,
                            forwarded_cnt = analytics_hourly.forwarded_cnt + EXCLUDED.forwarded_cnt,
                            review_cnt = analytics_hourly.review_cnt + EXCLUDED.review_cnt,
                            quarantined_cnt = analytics_hourly.quarantined_cnt + EXCLUDED.quarantined_cnt,
                            unscored_cnt = analytics_hourly.unscored_cnt + EXCLUDED.unscored_cnt,
                            failed_deliveries = analytics_hourly.failed_deliveries + EXCLUDED.failed_deliveries,
                            feedback_fp = analytics_hourly.feedback_fp + EXCLUDED.feedback_fp,
                            feedback_fn = analytics_hourly.feedback_fn + EXCLUDED.feedback_fn,
                            score_buckets = ARRAY[
                                analytics_hourly.score_buckets[1] + EXCLUDED.score_buckets[1],
                                analytics_hourly.score_buckets[2] + EXCLUDED.score_buckets[2],
                                analytics_hourly.score_buckets[3] + EXCLUDED.score_buckets[3],
                                analytics_hourly.score_buckets[4] + EXCLUDED.score_buckets[4],
                                analytics_hourly.score_buckets[5] + EXCLUDED.score_buckets[5],
                                analytics_hourly.score_buckets[6] + EXCLUDED.score_buckets[6],
                                analytics_hourly.score_buckets[7] + EXCLUDED.score_buckets[7],
                                analytics_hourly.score_buckets[8] + EXCLUDED.score_buckets[8],
                                analytics_hourly.score_buckets[9] + EXCLUDED.score_buckets[9],
                                analytics_hourly.score_buckets[10] + EXCLUDED.score_buckets[10]
                            ],
                            decision_ms_sum = analytics_hourly.decision_ms_sum + EXCLUDED.decision_ms_sum,
                            scored_cnt = analytics_hourly.scored_cnt + EXCLUDED.scored_cnt;
                        """,
                        conn,
                        tx);

                    cmd.Parameters.AddWithValue("ep", endpointId);
                    cmd.Parameters.AddWithValue("hour", bucketHour);
                    cmd.Parameters.AddWithValue("total", d.TotalIn);
                    cmd.Parameters.AddWithValue("fwd", d.ForwardedCnt);
                    cmd.Parameters.AddWithValue("rev", d.ReviewCnt);
                    cmd.Parameters.AddWithValue("quar", d.QuarantinedCnt);
                    cmd.Parameters.AddWithValue("unsc", d.UnscoredCnt);
                    cmd.Parameters.AddWithValue("fail", d.FailedDeliveries);
                    cmd.Parameters.AddWithValue("fp", d.FeedbackFp);
                    cmd.Parameters.AddWithValue("fn", d.FeedbackFn);
                    cmd.Parameters.Add(new NpgsqlParameter("buckets", NpgsqlDbType.Array | NpgsqlDbType.Integer)
                    {
                        Value = d.ScoreBuckets
                    });
                    cmd.Parameters.AddWithValue("msSum", d.DecisionMsSum);
                    cmd.Parameters.AddWithValue("scored", d.ScoredCnt);

                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
            }
            finally
            {
                if (shouldClose)
                {
                    await conn.CloseAsync();
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to flush {Count} analytics_hourly buckets; re-merging deltas.", snapshot.Count);
            foreach (var (endpointId, bucketHour, d) in snapshot)
            {
                var target = _deltas.GetOrAdd((endpointId, bucketHour), _ => new BucketDelta());
                target.Merge(d);
            }

            throw;
        }
    }

    public static DateTimeOffset TruncateToUtcHour(DateTimeOffset dt)
    {
        var utc = dt.UtcDateTime;
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }

    private sealed record BucketSnapshot(
        int TotalIn,
        int ForwardedCnt,
        int ReviewCnt,
        int QuarantinedCnt,
        int UnscoredCnt,
        int FailedDeliveries,
        int FeedbackFp,
        int FeedbackFn,
        int[] ScoreBuckets,
        long DecisionMsSum,
        int ScoredCnt);

    private sealed class BucketDelta
    {
        public object Sync { get; } = new();
        public int TotalIn;
        public int ForwardedCnt;
        public int ReviewCnt;
        public int QuarantinedCnt;
        public int UnscoredCnt;
        public int FailedDeliveries;
        public int FeedbackFp;
        public int FeedbackFn;
        public int[] ScoreBuckets = new int[10];
        public long DecisionMsSum;
        public int ScoredCnt;

        public BucketSnapshot ToSnapshot()
        {
            lock (Sync)
            {
                return new BucketSnapshot(
                    TotalIn,
                    ForwardedCnt,
                    ReviewCnt,
                    QuarantinedCnt,
                    UnscoredCnt,
                    FailedDeliveries,
                    FeedbackFp,
                    FeedbackFn,
                    (int[])ScoreBuckets.Clone(),
                    DecisionMsSum,
                    ScoredCnt);
            }
        }

        public void Merge(BucketSnapshot s)
        {
            lock (Sync)
            {
                TotalIn += s.TotalIn;
                ForwardedCnt += s.ForwardedCnt;
                ReviewCnt += s.ReviewCnt;
                QuarantinedCnt += s.QuarantinedCnt;
                UnscoredCnt += s.UnscoredCnt;
                FailedDeliveries += s.FailedDeliveries;
                FeedbackFp += s.FeedbackFp;
                FeedbackFn += s.FeedbackFn;
                for (var i = 0; i < 10; i++)
                {
                    ScoreBuckets[i] += s.ScoreBuckets[i];
                }

                DecisionMsSum += s.DecisionMsSum;
                ScoredCnt += s.ScoredCnt;
            }
        }
    }
}
