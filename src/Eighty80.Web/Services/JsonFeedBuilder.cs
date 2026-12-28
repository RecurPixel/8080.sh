using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eighty80.Domain.Entities;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.Web.Services;

public sealed record FeedBuildResult(byte[] JsonUtf8, string WeakETag, int ItemCount);

/// <summary>
/// Builds JSON Feed 1.1 documents (https://jsonfeed.org/version/1.1) with _x8080 metadata,
/// weak ETag calculation, and a hard cap strictly under 100 KB (100,000 bytes).
/// </summary>
public static class JsonFeedBuilder
{
    public const int MaxFeedBytes = 100_000;
    public const int MaxItems = 50;
    public const string ContentType = "application/feed+json; charset=utf-8";

    public static FeedBuildResult Build(
        Endpoint endpoint,
        IReadOnlyList<(WebhookEvent Event, string? CleanedPayload)> entries,
        string? homePageUrl = null,
        string? feedUrl = null,
        string? filterKey = null)
    {
        var latestId = entries.Count > 0 ? entries[0].Event.Id : Guid.Empty;
        var maxUpdated = entries.Count > 0 ? entries.Max(e => e.Event.UpdatedAt) : endpoint.CreatedAt;
        var etag = ComputeWeakETag(endpoint.Id, latestId, maxUpdated, entries.Count, filterKey);

        var selected = entries.Take(MaxItems).ToList();
        while (true)
        {
            var root = new JsonObject
            {
                ["version"] = "https://jsonfeed.org/version/1.1",
                ["title"] = $"8080.sh · {endpoint.Slug}",
                ["home_page_url"] = homePageUrl ?? $"/e/{endpoint.Id:D}",
                ["feed_url"] = feedUrl ?? string.Empty,
                ["items"] = BuildItemsArray(selected)
            };

            var utf8 = JsonSerializer.SerializeToUtf8Bytes(root);
            if (utf8.Length <= MaxFeedBytes || selected.Count == 0)
            {
                return new FeedBuildResult(utf8, etag, selected.Count);
            }

            // Trim oldest items until strictly under 100 KB
            selected.RemoveAt(selected.Count - 1);
        }
    }

    public static string ComputeWeakETag(
        Guid endpointId,
        Guid latestEventId,
        DateTimeOffset maxUpdatedAt,
        int count,
        string? filterKey = null)
    {
        var material = $"{endpointId:N}:{latestEventId:N}:{maxUpdatedAt.ToUnixTimeMilliseconds()}:{count}:{filterKey ?? "default"}";
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(material), hash);
        return $"W/\"{Convert.ToHexStringLower(hash[..8])}\"";
    }

    private static JsonArray BuildItemsArray(List<(WebhookEvent Event, string? CleanedPayload)> selected)
    {
        var arr = new JsonArray();
        foreach (var (ev, payload) in selected)
        {
            var scoreText = ev.Score.HasValue ? $"{ev.Score.Value:0.00}" : "unscored";
            var item = new JsonObject
            {
                ["id"] = ev.Id.ToString("D"),
                ["title"] = $"{ev.SourceLabel} ({scoreText} · {ev.Route.ToString().ToLowerInvariant()})",
                ["content_text"] = TruncatePayload(payload ?? "{}", 1500),
                ["date_published"] = ev.ReceivedAt.ToUniversalTime().ToString("O"),
                ["_x8080"] = new JsonObject
                {
                    ["score"] = ev.Score,
                    ["route"] = ev.Route.ToString().ToLowerInvariant(),
                    ["rule_version"] = ev.RuleVersion,
                    ["source_label"] = ev.SourceLabel,
                    ["received_at"] = ev.ReceivedAt.ToUniversalTime().ToString("O"),
                    ["ai_provider"] = ev.AiProviderUsed
                }
            };
            arr.Add(item);
        }

        return arr;
    }

    private static string TruncatePayload(string payload, int maxLen) =>
        payload.Length <= maxLen ? payload : payload[..maxLen] + "…";
}
