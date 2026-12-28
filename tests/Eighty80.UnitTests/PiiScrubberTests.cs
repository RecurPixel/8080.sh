using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Ingest;

namespace Eighty80.UnitTests;

public sealed class PiiScrubberTests
{
    private readonly PiiScrubber _scrubber = new();

    [Fact]
    public void ExtractAndScrub_AppliesPresetAllowlistAndExtractsMetadata()
    {
        const string stripeJson = """
        {
          "id": "evt_999",
          "type": "invoice.payment_failed",
          "livemode": true,
          "secret_extra": "should-be-dropped",
          "data": {
            "object": {
              "id": "in_123",
              "status": "open",
              "amount_due": 4900,
              "customer_email": "ignored@example.com"
            }
          }
        }
        """;

        var result = _scrubber.ExtractAndScrub(Encoding.UTF8.GetBytes(stripeJson), SourcePreset.Stripe);
        Assert.Equal("invoice.payment_failed", result.ExtractedSourceLabel);
        Assert.Equal("evt_999", result.ExtractedEventId);
        Assert.DoesNotContain("secret_extra", result.CleanedJson);
        Assert.DoesNotContain("ignored@example.com", result.CleanedJson);
        Assert.Contains("in_123", result.CleanedJson);
        Assert.Contains("4900", result.CleanedJson);
    }

    [Fact]
    public void Scrub_RedactsAllFourStagesWhilePreservingNonLuhnIds()
    {
        const string json = """
        {
          "authorization": "Bearer super-secret-jwt",
          "api_key": "raw-api-key",
          "note": "Bearer abc.def.ghi sk-1234567890abcdef ghp_1234567890abcdefghij AKIAIOSFODNN7EXAMPLE",
          "link": "https://example.com/hook?token=secret123&sig=abcd9999&ok=1",
          "card": "Charged 4111-1111-1111-1111 on file",
          "timestamp_ms": "1735363200123",
          "non_luhn_id": "1234567890123456",
          "contact": "Reach jane.doe@example.org ASAP"
        }
        """;

        var result = _scrubber.Scrub(json);
        Assert.DoesNotContain("super-secret-jwt", result.CleanedJson);
        Assert.DoesNotContain("raw-api-key", result.CleanedJson);
        Assert.DoesNotContain("sk-1234567890abcdef", result.CleanedJson);
        Assert.DoesNotContain("ghp_1234567890abcdefghij", result.CleanedJson);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", result.CleanedJson);
        Assert.DoesNotContain("secret123", result.CleanedJson);
        Assert.DoesNotContain("abcd9999", result.CleanedJson);
        Assert.DoesNotContain("4111-1111-1111-1111", result.CleanedJson);
        Assert.DoesNotContain("jane.doe@example.org", result.CleanedJson);

        Assert.Contains("[REDACTED_SECRET]", result.CleanedJson);
        Assert.Contains("[REDACTED_TOKEN]", result.CleanedJson);
        Assert.Contains("token=[REDACTED]", result.CleanedJson);
        Assert.Contains("sig=[REDACTED]", result.CleanedJson);
        Assert.Contains("[REDACTED_CC]", result.CleanedJson);
        Assert.Contains("[REDACTED_EMAIL]", result.CleanedJson);

        // Non-Luhn 13-digit Unix ms timestamp and non-Luhn ID stay intact
        Assert.Contains("1735363200123", result.CleanedJson);
        Assert.Contains("1234567890123456", result.CleanedJson);
        Assert.True(result.RedactionCount >= 9);
    }

    [Fact]
    public void ExtractAndScrub_RejectsJsonDeeperThanMaxDepth16()
    {
        var deep = new string('{', 20).Replace("{", "{\"a\":") + "1" + new string('}', 20);
        Assert.ThrowsAny<JsonException>(() =>
            _scrubber.ExtractAndScrub(Encoding.UTF8.GetBytes(deep), SourcePreset.Generic));
    }

    [Fact]
    public void Scrub_TruncatesOversizedStringsAndResistsReDoS()
    {
        // Warm up generated regexes before timing the 50 KB pathological input
        _scrubber.Scrub("""{"msg":"warmup@example.com"}""");

        var evil = new string('a', 50_000) + "@";
        var json = JsonSerializer.Serialize(new { msg = evil });

        var sw = Stopwatch.StartNew();
        var result = _scrubber.Scrub(json);
        sw.Stop();

        Assert.True(result.WasTruncated);
        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected <100ms, took {sw.ElapsedMilliseconds}ms");
    }
}
