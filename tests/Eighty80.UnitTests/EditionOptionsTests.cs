using Eighty80.Application.Options;
using Eighty80.Domain.Enums;

namespace Eighty80.UnitTests;

public sealed class EditionOptionsTests
{
    [Theory]
    [InlineData("Cloud", EditionMode.Cloud)]
    [InlineData("cloud", EditionMode.Cloud)]
    [InlineData("SelfHosted", EditionMode.SelfHosted)]
    [InlineData("selfhosted", EditionMode.SelfHosted)]
    [InlineData(null, EditionMode.SelfHosted)]
    [InlineData("", EditionMode.SelfHosted)]
    public void ParseMode_HandlesValidAndDefaultValues(string? raw, EditionMode expected)
    {
        Assert.Equal(expected, EditionOptions.ParseMode(raw));
    }

    [Fact]
    public void ParseMode_RejectsInvalidAndExplicitMissing()
    {
        Assert.Throws<ArgumentException>(() => EditionOptions.ParseMode("Enterprise"));
        Assert.Throws<ArgumentException>(() => EditionOptions.ParseMode(null, requireExplicit: true));
        Assert.Throws<ArgumentException>(() => EditionOptions.ParseMode("   ", requireExplicit: true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(366)]
    public void Validate_RejectsOutOfRangeRetentionDays(int days)
    {
        var opts = new EditionOptions { PayloadRetentionDays = days };
        Assert.Throws<InvalidOperationException>(() => opts.Validate());
    }

    [Fact]
    public void Validate_RejectsWhitespaceKeysPathAndAcceptsValidConfig()
    {
        var bad = new EditionOptions { DataProtectionKeysPath = "   " };
        Assert.Throws<InvalidOperationException>(() => bad.Validate());

        var cloud = new EditionOptions { Mode = EditionMode.Cloud, PayloadRetentionDays = 2 };
        cloud.Validate();
        Assert.True(cloud.IsCloud);
        Assert.False(cloud.IsSelfHosted);
    }
}
