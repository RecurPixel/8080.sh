using System.Collections.Concurrent;

namespace Eighty80.Infrastructure.DecisionAi;

public enum CircuitBreakerState
{
    Closed,
    Open,
    HalfOpen
}

public sealed record DegradedRecoverySummary(Guid EndpointId, int UnscoredForwarded, int HeldSuppressed);

/// <summary>
/// Per-provider circuit breaker:
/// Closed -> Open after 5 consecutive failures within 30s;
/// 30s cooldown -> HalfOpen 1-call probe.
/// While Open, per-endpoint cap allows up to 5 unscored forwards/min, holds excess,
/// and tracks totals for a single recovery summary when scoring recovers.
/// </summary>
public sealed class DecisionCircuitBreaker(TimeProvider timeProvider)
{
    public const int FailureThreshold = 5;
    public const int UnscoredPerMinCap = 5;
    public static readonly TimeSpan FailureWindow = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CooldownPeriod = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan UnscoredWindow = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, ProviderBreaker> _breakers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, DegradedEndpointWindow> _degradedWindows = new();

    public static string GetBreakerKey(string providerKey, Guid endpointId, bool hasByok)
    {
        if (hasByok || providerKey.Equals(OpenAiCompatDecisionEngine.Key, StringComparison.OrdinalIgnoreCase))
        {
            return $"byok:{providerKey.Trim().ToLowerInvariant()}:{endpointId:N}";
        }

        return providerKey.Trim().ToLowerInvariant();
    }

    public CircuitBreakerState GetState(string providerKey)
    {
        var breaker = _breakers.GetOrAdd(providerKey, _ => new ProviderBreaker());
        var now = timeProvider.GetUtcNow();
        lock (breaker.Sync)
        {
            RefreshState(breaker, now);
            return breaker.State;
        }
    }

    public bool TryAcquireCall(string providerKey, out bool isHalfOpenProbe)
    {
        isHalfOpenProbe = false;
        var breaker = _breakers.GetOrAdd(providerKey, _ => new ProviderBreaker());
        var now = timeProvider.GetUtcNow();

        lock (breaker.Sync)
        {
            RefreshState(breaker, now);

            if (breaker.State == CircuitBreakerState.Closed)
            {
                return true;
            }

            if (breaker.State == CircuitBreakerState.HalfOpen && !breaker.ProbeInFlight)
            {
                breaker.ProbeInFlight = true;
                isHalfOpenProbe = true;
                return true;
            }

            return false;
        }
    }

    public void RecordSuccess(string providerKey, out bool recoveredFromOpen)
    {
        recoveredFromOpen = false;
        var breaker = _breakers.GetOrAdd(providerKey, _ => new ProviderBreaker());

        lock (breaker.Sync)
        {
            if (breaker.State is CircuitBreakerState.Open or CircuitBreakerState.HalfOpen)
            {
                recoveredFromOpen = true;
            }

            breaker.State = CircuitBreakerState.Closed;
            breaker.ProbeInFlight = false;
            breaker.ConsecutiveFailures = 0;
            breaker.OpenedAt = null;
            breaker.FailureTimestamps.Clear();
        }
    }

    public void RecordFailure(string providerKey)
    {
        var breaker = _breakers.GetOrAdd(providerKey, _ => new ProviderBreaker());
        var now = timeProvider.GetUtcNow();

        lock (breaker.Sync)
        {
            if (breaker.State == CircuitBreakerState.HalfOpen)
            {
                breaker.State = CircuitBreakerState.Open;
                breaker.ProbeInFlight = false;
                breaker.OpenedAt = now;
                return;
            }

            var cutoff = now - FailureWindow;
            while (breaker.FailureTimestamps.Count > 0 && breaker.FailureTimestamps.Peek() < cutoff)
            {
                breaker.FailureTimestamps.Dequeue();
            }

            breaker.FailureTimestamps.Enqueue(now);
            breaker.ConsecutiveFailures = breaker.FailureTimestamps.Count;

            if (breaker.ConsecutiveFailures >= FailureThreshold)
            {
                breaker.State = CircuitBreakerState.Open;
                breaker.ProbeInFlight = false;
                breaker.OpenedAt = now;
            }
        }
    }

    /// <summary>
    /// Enforces the 5 unscored forwards/min per-endpoint cap while a provider circuit is Open.
    /// Returns true if the event should be forwarded as 'unscored', false if held ('held').
    /// </summary>
    public bool TryAllowDegradedUnscored(Guid endpointId)
    {
        var now = timeProvider.GetUtcNow();
        var window = _degradedWindows.GetOrAdd(endpointId, _ => new DegradedEndpointWindow(now));

        lock (window.Sync)
        {
            if (now - window.WindowStart >= UnscoredWindow)
            {
                window.WindowStart = now;
                window.UnscoredInWindow = 0;
            }

            if (window.UnscoredInWindow < UnscoredPerMinCap)
            {
                window.UnscoredInWindow++;
                window.TotalUnscored++;
                return true;
            }

            window.TotalHeld++;
            return false;
        }
    }

    public IReadOnlyList<DegradedRecoverySummary> DrainRecoverySummaries(Guid? onlyEndpointId = null)
    {
        var summaries = new List<DegradedRecoverySummary>();
        var keys = onlyEndpointId.HasValue
            ? [onlyEndpointId.Value]
            : _degradedWindows.Keys.ToList();

        foreach (var endpointId in keys)
        {
            if (_degradedWindows.TryRemove(endpointId, out var window))
            {
                lock (window.Sync)
                {
                    if (window.TotalUnscored > 0 || window.TotalHeld > 0)
                    {
                        summaries.Add(new DegradedRecoverySummary(
                            endpointId,
                            window.TotalUnscored,
                            window.TotalHeld));
                    }
                }
            }
        }

        return summaries;
    }

    private static void RefreshState(ProviderBreaker breaker, DateTimeOffset now)
    {
        if (breaker.State == CircuitBreakerState.Open &&
            breaker.OpenedAt.HasValue &&
            now - breaker.OpenedAt.Value >= CooldownPeriod)
        {
            breaker.State = CircuitBreakerState.HalfOpen;
            breaker.ProbeInFlight = false;
        }
    }

    private sealed class ProviderBreaker
    {
        public object Sync { get; } = new();
        public CircuitBreakerState State { get; set; } = CircuitBreakerState.Closed;
        public bool ProbeInFlight { get; set; }
        public int ConsecutiveFailures { get; set; }
        public DateTimeOffset? OpenedAt { get; set; }
        public Queue<DateTimeOffset> FailureTimestamps { get; } = new();
    }

    private sealed class DegradedEndpointWindow(DateTimeOffset start)
    {
        public object Sync { get; } = new();
        public DateTimeOffset WindowStart { get; set; } = start;
        public int UnscoredInWindow { get; set; }
        public int TotalUnscored { get; set; }
        public int TotalHeld { get; set; }
    }
}
