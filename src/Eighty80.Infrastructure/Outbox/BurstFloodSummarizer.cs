using System.Collections.Concurrent;

namespace Eighty80.Infrastructure.Outbox;

public sealed record BurstDigestSummary(
    Guid EndpointId,
    int SuppressedCount,
    IReadOnlyDictionary<string, int> SourceTallies,
    DateTimeOffset WindowStartUtc,
    DateTimeOffset DrainedAtUtc,
    bool IsRecoverySummary = false,
    int UnscoredCount = 0,
    int HeldCount = 0);

/// <summary>
/// Per-endpoint 60s rolling burst flood protector (default max_alerts_per_min = 10).
/// Alerts 1..max pass through immediately; >max are suppressed and tallied by SourceLabel
/// for a single periodic burst_digest summary alert.
/// </summary>
public sealed class BurstFloodSummarizer(TimeProvider timeProvider)
{
    public const int DefaultMaxAlertsPerMin = 10;
    public static readonly TimeSpan RollingWindow = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<Guid, BurstBucket> _buckets = new();
    private readonly ConcurrentDictionary<Guid, BurstDigestSummary> _pendingDigests = new();

    public bool TryAllowImmediate(Guid endpointId, int maxAlertsPerMin, string sourceLabel)
    {
        var effectiveCap = maxAlertsPerMin > 0 ? maxAlertsPerMin : DefaultMaxAlertsPerMin;
        var now = timeProvider.GetUtcNow();
        var bucket = _buckets.GetOrAdd(endpointId, _ => new BurstBucket(now));

        lock (bucket.Sync)
        {
            if (now - bucket.WindowStart >= RollingWindow && bucket.SuppressedCount == 0)
            {
                bucket.WindowStart = now;
                bucket.AllowedInWindow = 0;
            }

            if (bucket.AllowedInWindow < effectiveCap)
            {
                bucket.AllowedInWindow++;
                return true;
            }

            bucket.SuppressedCount++;
            var key = string.IsNullOrWhiteSpace(sourceLabel) ? "event" : sourceLabel;
            bucket.SourceTallies[key] = bucket.SourceTallies.TryGetValue(key, out var existing)
                ? existing + 1
                : 1;
            return false;
        }
    }

    public IReadOnlyList<BurstDigestSummary> DrainSuppressed()
    {
        var now = timeProvider.GetUtcNow();
        var drained = new List<BurstDigestSummary>();

        foreach (var (endpointId, bucket) in _buckets)
        {
            lock (bucket.Sync)
            {
                if (bucket.SuppressedCount == 0)
                {
                    if (now - bucket.WindowStart >= RollingWindow)
                    {
                        bucket.WindowStart = now;
                        bucket.AllowedInWindow = 0;
                    }

                    continue;
                }

                drained.Add(new BurstDigestSummary(
                    endpointId,
                    bucket.SuppressedCount,
                    new Dictionary<string, int>(bucket.SourceTallies, StringComparer.Ordinal),
                    bucket.WindowStart,
                    now));

                bucket.WindowStart = now;
                bucket.AllowedInWindow = 0;
                bucket.SuppressedCount = 0;
                bucket.SourceTallies.Clear();
            }
        }

        return drained;
    }

    public void StoreDigest(Guid jobId, BurstDigestSummary summary) =>
        _pendingDigests[jobId] = summary;

    public bool TryTakeDigest(Guid jobId, out BurstDigestSummary summary) =>
        _pendingDigests.TryRemove(jobId, out summary!);

    private sealed class BurstBucket(DateTimeOffset start)
    {
        public object Sync { get; } = new();
        public DateTimeOffset WindowStart { get; set; } = start;
        public int AllowedInWindow { get; set; }
        public int SuppressedCount { get; set; }
        public Dictionary<string, int> SourceTallies { get; } = new(StringComparer.Ordinal);
    }
}
