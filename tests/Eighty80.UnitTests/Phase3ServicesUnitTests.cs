using Eighty80.Web.Services;

namespace Eighty80.UnitTests;

public sealed class Phase3ServicesUnitTests
{
    [Fact]
    public void TurnstileValidator_ValidatesSuccessActionAndHostname()
    {
        var ok = TurnstileValidator.ValidateSiteVerifyJson(
            """{"success":true,"action":"playground_run","hostname":"8080.sh"}""",
            "playground_run",
            "8080.sh");
        Assert.True(ok.IsValid);

        var badSuccess = TurnstileValidator.ValidateSiteVerifyJson(
            """{"success":false,"action":"playground_run","hostname":"8080.sh"}""",
            "playground_run",
            "8080.sh");
        Assert.False(badSuccess.IsValid);

        var badAction = TurnstileValidator.ValidateSiteVerifyJson(
            """{"success":true,"action":"other","hostname":"8080.sh"}""",
            "playground_run",
            "8080.sh");
        Assert.False(badAction.IsValid);

        var badHost = TurnstileValidator.ValidateSiteVerifyJson(
            """{"success":true,"action":"playground_run","hostname":"evil.example"}""",
            "playground_run",
            "8080.sh");
        Assert.False(badHost.IsValid);

        var badJson = TurnstileValidator.ValidateSiteVerifyJson("not-json", "playground_run", "8080.sh");
        Assert.False(badJson.IsValid);
    }

    [Fact]
    public void VagueRuleDetector_FlagsEmptyTooLongAndVagueRules()
    {
        Assert.NotNull(VagueRuleDetector.Check(""));
        Assert.NotNull(VagueRuleDetector.Check("errors"));
        Assert.NotNull(VagueRuleDetector.Check("urgent"));
        Assert.NotNull(VagueRuleDetector.Check(new string('x', 201)));
        Assert.Null(VagueRuleDetector.Check("type == invoice.payment_failed && data.object.amount_due >= 5000"));
        Assert.Contains("positive yes/no question", VagueRuleDetector.Check("Do not alert on test mode events"));
        Assert.Contains("positive yes/no question", VagueRuleDetector.Check("Never notify on warnings"));
        Assert.Contains("positive yes/no question", VagueRuleDetector.Check("Ignore benign logs"));
    }

    [Fact]
    public void JsonFeedBuilder_EmitsV11WithX8080WeakETagAndCapsUnder100Kb()
    {
        var ep = new Eighty80.Domain.Entities.Endpoint { Slug = "feed-test" };
        var now = DateTimeOffset.UtcNow;

        var entries = Enumerable.Range(0, 50)
            .Select(i => (
                new Eighty80.Domain.Entities.WebhookEvent
                {
                    EndpointId = ep.Id,
                    SourceLabel = $"stripe.event.{i}",
                    Route = Eighty80.Domain.Enums.EventRoute.Forwarded,
                    Score = 0.91f,
                    RuleVersion = 2,
                    AiProviderUsed = "rules",
                    ReceivedAt = now.AddSeconds(-i),
                    UpdatedAt = now.AddSeconds(-i)
                },
                (string?)new string('x', 4000)))
            .ToList();

        var feed = JsonFeedBuilder.Build(ep, entries, "https://8080.sh/e/1", "https://8080.sh/feed/tok.json");
        Assert.StartsWith("W/\"", feed.WeakETag);
        Assert.True(feed.JsonUtf8.Length <= JsonFeedBuilder.MaxFeedBytes);

        var text = System.Text.Encoding.UTF8.GetString(feed.JsonUtf8);
        Assert.Contains("https://jsonfeed.org/version/1.1", text);
        Assert.Contains("\"_x8080\"", text);

        // Deterministic ETag for identical input
        var feed2 = JsonFeedBuilder.Build(ep, entries, "https://8080.sh/e/1", "https://8080.sh/feed/tok.json");
        Assert.Equal(feed.WeakETag, feed2.WeakETag);
    }

    [Fact]
    public void SvgAnalyticsRenderer_ComputesSummaryAndRendersCspSafeSvgs()
    {
        var rows = new List<Eighty80.Domain.Entities.AnalyticsHourly>
        {
            new()
            {
                TotalIn = 10,
                ForwardedCnt = 3,
                ReviewCnt = 2,
                QuarantinedCnt = 5,
                UnscoredCnt = 0,
                FailedDeliveries = 1,
                FeedbackFp = 1,
                FeedbackFn = 2,
                ScoreBuckets = [2, 1, 1, 1, 0, 1, 1, 0, 1, 2],
                DecisionMsSum = 500,
                ScoredCnt = 10
            }
        };

        var summary = SvgAnalyticsRenderer.ComputeSummary(rows);
        Assert.Equal(10, summary.TotalIn);
        Assert.Equal(50.0, summary.NoiseReductionPercent);
        Assert.Equal(50.0, summary.AvgDecisionMs);

        var histSvg = SvgAnalyticsRenderer.RenderScoreHistogramSvg(summary.ScoreBuckets, 0.45f, 0.80f);
        Assert.Contains("<svg", histSvg);
        Assert.DoesNotContain("style=", histSvg);
        Assert.Contains("F 0.45", histSvg);
        Assert.Contains("T 0.80", histSvg);

        var breakdownSvg = SvgAnalyticsRenderer.RenderRouteBreakdownSvg(summary);
        Assert.Contains("<svg", breakdownSvg);
        Assert.DoesNotContain("style=", breakdownSvg);

        var meterSvg = SvgAnalyticsRenderer.RenderScoreMeterSvg(0.91f, 0.45f, 0.80f);
        Assert.Contains("role=\"meter\"", meterSvg);
        Assert.DoesNotContain("style=", meterSvg);
    }

    [Fact]
    public async Task SseStream_DisconnectMidWait_ThrowsZeroNotSupportedExceptionsAndCleansUpSubscriber()
    {
        var broadcaster = new Eighty80.Infrastructure.Streaming.EventStreamBroadcaster();
        var endpointId = Guid.CreateVersion7();

        for (var i = 0; i < 10; i++)
        {
            using var cts = new CancellationTokenSource();
            var receivedPing = false;

            var streamTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var item in Eighty80.Web.Endpoints.SseEndpoints.StreamLiveLoopAsync(
                        endpointId,
                        broadcaster,
                        pingInterval: TimeSpan.FromMilliseconds(5),
                        idleTimeout: TimeSpan.FromSeconds(5),
                        cts.Token))
                    {
                        if (item.EventType == "ping")
                        {
                            receivedPing = true;
                            await Task.Delay(2);
                            await cts.CancelAsync();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });

            await streamTask;
            Assert.True(receivedPing);
        }

        // Publish after all cancelled streams finish; must succeed cleanly with zero exceptions
        broadcaster.Publish(new Eighty80.Application.Abstractions.EventStreamMessage(
            Guid.CreateVersion7(),
            endpointId,
            "test",
            Eighty80.Domain.Enums.EventRoute.Forwarded,
            0.9f,
            DateTimeOffset.UtcNow));
    }
}
