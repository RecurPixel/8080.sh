using Eighty80.Infrastructure.DecisionAi;

namespace Eighty80.UnitTests;

public sealed class DecisionCircuitBreakerTests
{
    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    [Fact]
    public void Breaker_TripsAfterFiveFailures_CapsUnscoredAtFivePerMin_AndRecoversWithSummary()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero));
        var breaker = new DecisionCircuitBreaker(clock);
        var endpointId = Guid.CreateVersion7();

        for (var i = 0; i < 4; i++)
        {
            breaker.RecordFailure("clef_flash");
            Assert.Equal(CircuitBreakerState.Closed, breaker.GetState("clef_flash"));
        }

        // 5th consecutive failure within 30s opens the circuit
        breaker.RecordFailure("clef_flash");
        Assert.Equal(CircuitBreakerState.Open, breaker.GetState("clef_flash"));
        Assert.False(breaker.TryAcquireCall("clef_flash", out _));

        // 5 unscored forwards allowed per min; excess held
        for (var i = 0; i < 5; i++)
        {
            Assert.True(breaker.TryAllowDegradedUnscored(endpointId));
        }

        Assert.False(breaker.TryAllowDegradedUnscored(endpointId));
        Assert.False(breaker.TryAllowDegradedUnscored(endpointId));

        // After 30s cooldown, single HalfOpen probe is allowed
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(CircuitBreakerState.HalfOpen, breaker.GetState("clef_flash"));
        Assert.True(breaker.TryAcquireCall("clef_flash", out var isProbe));
        Assert.True(isProbe);
        Assert.False(breaker.TryAcquireCall("clef_flash", out _)); // only 1 probe in flight

        // Probe succeeds -> Closed + single recovery summary
        breaker.RecordSuccess("clef_flash", out var recovered);
        Assert.True(recovered);
        Assert.Equal(CircuitBreakerState.Closed, breaker.GetState("clef_flash"));

        var summaries = breaker.DrainRecoverySummaries();
        var summary = Assert.Single(summaries);
        Assert.Equal(endpointId, summary.EndpointId);
        Assert.Equal(5, summary.UnscoredForwarded);
        Assert.Equal(2, summary.HeldSuppressed);
        Assert.Empty(breaker.DrainRecoverySummaries());
    }
}
