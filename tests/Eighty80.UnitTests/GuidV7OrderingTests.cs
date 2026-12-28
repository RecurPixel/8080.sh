using Eighty80.Domain.Entities;
using Eighty80.Domain.ValueObjects;

namespace Eighty80.UnitTests;

public sealed class GuidV7OrderingTests
{
    [Fact]
    public void CreateVersion7_ProducesVersion7OrderedByTimestamp()
    {
        var t1 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMilliseconds(5);
        var t3 = t2.AddSeconds(1);

        var g1 = Guid.CreateVersion7(t1);
        var g2 = Guid.CreateVersion7(t2);
        var g3 = Guid.CreateVersion7(t3);

        Assert.Equal(7, g1.Version);
        Assert.Equal(7, g2.Version);
        Assert.Equal(7, g3.Version);

        Assert.True(string.CompareOrdinal(g1.ToString("D"), g2.ToString("D")) < 0);
        Assert.True(string.CompareOrdinal(g2.ToString("D"), g3.ToString("D")) < 0);
    }

    [Fact]
    public void DomainEntities_InitializePrimaryKeysAsVersion7()
    {
        Assert.Equal(7, new Account().Id.Version);
        Assert.Equal(7, new Endpoint().Id.Version);
        Assert.Equal(7, new Destination().Id.Version);
        Assert.Equal(7, new WebhookEvent().Id.Version);

        var job = new OutboxJob();
        Assert.Equal(7, job.Id.Version);
        Assert.Equal(7, job.DeliveryId.Version);
    }

    [Fact]
    public void ValueObjects_ValidateInvariants()
    {
        var id = Guid.CreateVersion7();
        var aad = new RowAad("endpoints", id, "hmac_secret_enc");
        Assert.Equal($"endpoints:{id:D}:hmac_secret_enc", aad.ToAadString());

        Assert.Throws<ArgumentException>(() => new RowAad("", id, "col"));
        Assert.Throws<ArgumentException>(() => new RowAad("tbl", Guid.Empty, "col"));
        Assert.Throws<ArgumentException>(() => new RowAad("tbl", id, " "));

        var ts = new ThresholdSettings(0.80f, 0.45f);
        Assert.Equal(0.80f, ts.Threshold);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ThresholdSettings(0.04f, 0.0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ThresholdSettings(1.00f, 0.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ThresholdSettings(0.50f, 0.50f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ThresholdSettings(0.50f, -0.01f));
    }
}
