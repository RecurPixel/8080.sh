using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;

namespace Eighty80.Infrastructure.Outbox;

public sealed record FormattedAlert(string Subject, string Body, string WebhookJsonBody);

/// <summary>
/// Formats destination notifications per the 8080.sh Design Brief:
///   Subject: {Preset} · {SourceLabel}
///   Fields:  up to 5 allowlisted fields from cleaned_payload
///   Footer:  Score 0.91 · Forwarded  |  Rule v{n} · 8080.sh
/// </summary>
public static class AlertFormatter
{
    public const int MaxPreviewFields = 5;

    public static FormattedAlert FormatEventAlert(
        Endpoint endpoint,
        WebhookEvent webhookEvent,
        string cleanedPayloadJson)
    {
        var presetLabel = FormatPreset(endpoint.SourcePreset);
        var sourceLabel = string.IsNullOrWhiteSpace(webhookEvent.SourceLabel)
            ? "event"
            : webhookEvent.SourceLabel;

        var subject = $"{presetLabel} · {sourceLabel}";
        var routeLabel = webhookEvent.Route == EventRoute.Unscored ? "Unscored" : webhookEvent.Route.ToString();
        var scoreLabel = webhookEvent.Score.HasValue
            ? $"Score {webhookEvent.Score.Value.ToString("0.00", CultureInfo.InvariantCulture)} · {routeLabel}"
            : $"Unscored · {routeLabel}";

        var fields = ExtractPreviewFields(cleanedPayloadJson, MaxPreviewFields);

        var sb = new StringBuilder();
        sb.AppendLine(subject);
        foreach (var (key, val) in fields)
        {
            sb.Append(key).Append(": ").AppendLine(val);
        }

        sb.AppendLine(scoreLabel);
        sb.Append("Rule v").Append(webhookEvent.RuleVersion).Append(" · 8080.sh");

        var jsonBody = new JsonObject
        {
            ["eventId"] = webhookEvent.Id.ToString("D"),
            ["endpointId"] = endpoint.Id.ToString("D"),
            ["preset"] = presetLabel,
            ["source"] = sourceLabel,
            ["score"] = webhookEvent.Score,
            ["route"] = routeLabel,
            ["ruleVersion"] = webhookEvent.RuleVersion,
            ["receivedAt"] = webhookEvent.ReceivedAt.ToUniversalTime().ToString("O"),
            ["payload"] = SafeParseJsonNode(cleanedPayloadJson)
        };

        return new FormattedAlert(subject, sb.ToString(), jsonBody.ToJsonString());
    }

    public static FormattedAlert FormatDigestAlert(BurstDigestSummary digest)
    {
        if (digest.IsRecoverySummary)
        {
            var recSubject = "8080.sh · Scoring Recovered";
            var recText =
                $"{recSubject}\n" +
                $"Decision AI scoring has recovered from degraded mode.\n" +
                $"Unscored forwarded: {digest.UnscoredCount} · Held: {digest.HeldCount}\n" +
                $"8080.sh";

            var recJson = new JsonObject
            {
                ["type"] = "recovery_summary",
                ["endpointId"] = digest.EndpointId.ToString("D"),
                ["unscoredCount"] = digest.UnscoredCount,
                ["heldCount"] = digest.HeldCount,
                ["at"] = digest.DrainedAtUtc.ToUniversalTime().ToString("O")
            };

            return new FormattedAlert(recSubject, recText, recJson.ToJsonString());
        }

        var subject = $"8080.sh · Burst Digest ({digest.SuppressedCount} suppressed)";
        var sb = new StringBuilder();
        sb.AppendLine(subject);
        foreach (var (source, count) in digest.SourceTallies.OrderByDescending(kvp => kvp.Value).Take(MaxPreviewFields))
        {
            sb.Append(source).Append(": ").AppendLine(count.ToString(CultureInfo.InvariantCulture));
        }

        sb.Append("Window: ")
            .Append(digest.WindowStartUtc.ToUniversalTime().ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture))
            .Append(" – ")
            .Append(digest.DrainedAtUtc.ToUniversalTime().ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture))
            .Append(" · 8080.sh");

        var talliesObj = new JsonObject();
        foreach (var (source, count) in digest.SourceTallies)
        {
            talliesObj[source] = count;
        }

        var json = new JsonObject
        {
            ["type"] = "burst_digest",
            ["endpointId"] = digest.EndpointId.ToString("D"),
            ["suppressedCount"] = digest.SuppressedCount,
            ["sourceTallies"] = talliesObj,
            ["windowStart"] = digest.WindowStartUtc.ToUniversalTime().ToString("O"),
            ["drainedAt"] = digest.DrainedAtUtc.ToUniversalTime().ToString("O")
        };

        return new FormattedAlert(subject, sb.ToString(), json.ToJsonString());
    }

    public static FormattedAlert FormatTestAlert(Endpoint endpoint)
    {
        var presetLabel = FormatPreset(endpoint.SourcePreset);
        var subject = $"{presetLabel} · test.ping";
        var body =
            $"{subject}\n" +
            $"endpoint: {endpoint.Slug}\n" +
            $"Score 1.00 · Test\n" +
            $"Rule v{endpoint.ActiveRuleVersion} · 8080.sh";

        var json = new JsonObject
        {
            ["type"] = "test",
            ["endpointId"] = endpoint.Id.ToString("D"),
            ["slug"] = endpoint.Slug,
            ["preset"] = presetLabel,
            ["ruleVersion"] = endpoint.ActiveRuleVersion,
            ["sentAt"] = DateTimeOffset.UtcNow.ToString("O")
        };

        return new FormattedAlert(subject, body, json.ToJsonString());
    }

    private static List<(string Key, string Value)> ExtractPreviewFields(string cleanedPayloadJson, int maxFields)
    {
        var fields = new List<(string, string)>(maxFields);
        if (string.IsNullOrWhiteSpace(cleanedPayloadJson))
        {
            return fields;
        }

        try
        {
            using var doc = JsonDocument.Parse(cleanedPayloadJson);
            Flatten(doc.RootElement, prefix: null, fields, maxFields);
        }
        catch (JsonException)
        {
            // Omit preview fields on malformed JSON
        }

        return fields;
    }

    private static void Flatten(JsonElement el, string? prefix, List<(string, string)> output, int maxFields)
    {
        if (output.Count >= maxFields)
        {
            return;
        }

        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                if (output.Count >= maxFields)
                {
                    break;
                }

                var nextPrefix = prefix is null ? prop.Name : $"{prefix}.{prop.Name}";
                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    Flatten(prop.Value, nextPrefix, output, maxFields);
                }
                else
                {
                    var val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
                    if (val.Length > 120)
                    {
                        val = string.Concat(val.AsSpan(0, 117), "...");
                    }

                    output.Add((nextPrefix, val));
                }
            }
        }
    }

    private static JsonNode? SafeParseJsonNode(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return JsonValue.Create(json);
        }
    }

    private static string FormatPreset(SourcePreset preset) => preset switch
    {
        SourcePreset.Stripe => "Stripe",
        SourcePreset.GitHub => "GitHub",
        SourcePreset.Sentry => "Sentry",
        SourcePreset.Paddle => "Paddle",
        SourcePreset.StdWebhooks => "StdWebhooks",
        SourcePreset.Notify => "Notify",
        _ => "Generic"
    };
}
