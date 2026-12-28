using Eighty80.Infrastructure.Outbox;

namespace Eighty80.UnitTests;

public sealed class BurstFloodSummarizerTests
{
    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    [Fact]
    public void Summarizer_AllowsTenImmediateThenTalliesAndDrainsIntoSingleDigest()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero));
        var summarizer = new BurstFloodSummarizer(clock);
        var endpointId = Guid.CreateVersion7();

        for (var i = 0; i < 10; i++)
        {
            Assert.True(summarizer.TryAllowImmediate(endpointId, 10, "invoice.payment_failed"));
        }

        // >10 are suppressed and tallied by source label
        Assert.False(summarizer.TryAllowImmediate(endpointId, 10, "invoice.payment_failed"));
        Assert.False(summarizer.TryAllowImmediate(endpointId, 10, "invoice.payment_failed"));
        Assert.False(summarizer.TryAllowImmediate(endpointId, 10, "charge.dispute.created"));

        clock.Advance(TimeSpan.FromSeconds(60));
        var digests = summarizer.DrainSuppressed();
        var digest = Assert.Single(digests);
        Assert.Equal(endpointId, digest.EndpointId);
        Assert.Equal(3, digest.SuppressedCount);
        Assert.Equal(2, digest.SourceTallies["invoice.payment_failed"]);
        Assert.Equal(1, digest.SourceTallies["charge.dispute.created"]);

        // Subsequent drain is empty and counter is reset
        Assert.Empty(summarizer.DrainSuppressed());
        Assert.True(summarizer.TryAllowImmediate(endpointId, 10, "invoice.payment_failed"));
    }
}
