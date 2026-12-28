using System.Text;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Ingest;
using Eighty80.Web.Copy;
using Eighty80.Web.Services;

namespace Eighty80.UnitTests;

public sealed class PlaygroundDemoScorerTests
{
    [Theory]
    [InlineData("stripe-declined", 0.85f, 1.0f)]
    [InlineData("sentry-crash", 0.85f, 1.0f)]
    [InlineData("github-secret", 0.85f, 1.0f)]
    public void UrgentPresets_ScoreInForwardedBand(string key, float min, float max)
    {
        var preset = CopyDeck.PlaygroundPresets.Single(p => p.Key == key);
        var sourcePreset = Enum.Parse<SourcePreset>(preset.SourcePreset, ignoreCase: true);
        var scrubber = new PiiScrubber();
        var scrubbed = scrubber.ExtractAndScrub(Encoding.UTF8.GetBytes(preset.PayloadJson), sourcePreset);

        var result = PlaygroundDemoScorer.Score(preset.PlainEnglishRule, scrubbed.CleanedJson);
        Assert.InRange(result.Score, min, max);
    }

    [Theory]
    [InlineData("stripe-small", 0.0f, 0.20f)]
    [InlineData("sentry-resize", 0.0f, 0.20f)]
    [InlineData("github-feature", 0.0f, 0.20f)]
    public void NoisyPresets_ScoreInQuarantinedBand(string key, float min, float max)
    {
        var preset = CopyDeck.PlaygroundPresets.Single(p => p.Key == key);
        var sourcePreset = Enum.Parse<SourcePreset>(preset.SourcePreset, ignoreCase: true);
        var scrubber = new PiiScrubber();
        var scrubbed = scrubber.ExtractAndScrub(Encoding.UTF8.GetBytes(preset.PayloadJson), sourcePreset);

        var result = PlaygroundDemoScorer.Score(preset.PlainEnglishRule, scrubbed.CleanedJson);
        Assert.InRange(result.Score, min, max);
    }

    [Fact]
    public void BorderlinePayloads_ScoreInReviewBand_And_EditsChangeScore()
    {
        var nearThresholdStripe = """{"type":"invoice.payment_failed","data":{"object":{"status":"open","amount_due":7500}}}""";
        var borderStripe = PlaygroundDemoScorer.Score("Did a payment over $100 fail?", nearThresholdStripe);
        Assert.InRange(borderStripe.Score, 0.45f, 0.79f);

        var errorSentry = """{"data":{"issue":{"level":"error","title":"HTTP 500 on export"}}}""";
        var borderSentry = PlaygroundDemoScorer.Score("Is this a production crash affecting customers?", errorSentry);
        Assert.InRange(borderSentry.Score, 0.45f, 0.79f);

        // Editing the rule / payload dynamically changes the result (never locked to preset key)
        var raisedThreshold = PlaygroundDemoScorer.Score("Did a payment over $500 fail?", """{"type":"invoice.payment_failed","data":{"object":{"status":"open","amount_due":25000}}}""");
        Assert.InRange(raisedThreshold.Score, 0.45f, 0.79f);

        var muchHigherThreshold = PlaygroundDemoScorer.Score("Did a payment over $1000 fail?", """{"type":"invoice.payment_failed","data":{"object":{"status":"open","amount_due":25000}}}""");
        Assert.True(muchHigherThreshold.Score < 0.45f);
    }

    [Fact]
    public void CopyDeck_AllPlaygroundPresets_UsePlainEnglishRules()
    {
        Assert.Equal(6, CopyDeck.PlaygroundPresets.Length);
        foreach (var preset in CopyDeck.PlaygroundPresets)
        {
            Assert.EndsWith("?", preset.PlainEnglishRule);
            Assert.DoesNotContain("==", preset.PlainEnglishRule);
            Assert.DoesNotContain("&&", preset.PlainEnglishRule);
        }
    }
}
