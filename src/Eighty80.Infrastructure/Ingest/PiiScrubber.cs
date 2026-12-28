using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Enums;

namespace Eighty80.Infrastructure.Ingest;

public sealed partial class PiiScrubber : IPiiScrubber
{
    public const int MaxJsonDepth = 16;
    public const int MaxStringLength = 2048;

    private static readonly HashSet<string> StripeZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "bif", "clp", "djf", "gnf", "jpy", "kmf", "krw", "mga",
        "pyg", "rwf", "ugx", "vnd", "vuv", "xaf", "xof", "xpf"
    };

    private static readonly string[] StripeAmountFields =
    [
        "amount", "amount_due", "amount_paid", "amount_remaining", "amount_refunded"
    ];

    private static readonly IReadOnlyDictionary<SourcePreset, string[]> DefaultAllowlists =
        new Dictionary<SourcePreset, string[]>
        {
            [SourcePreset.Stripe] =
            [
                "id", "type", "livemode", "data.object.id", "data.object.status",
                "data.object.amount_due", "data.object.amount", "data.object.amount_paid",
                "data.object.amount_remaining", "data.object.amount_refunded", "data.object.currency"
            ],
            [SourcePreset.GitHub] =
            [
                "action", "repository.full_name", "sender.login", "ref",
                "pull_request.title", "issue.title"
            ],
            [SourcePreset.Sentry] =
            [
                "action", "data.issue.shortId", "data.issue.title",
                "data.issue.culprit", "data.issue.level", "data.issue.status"
            ],
            [SourcePreset.Paddle] =
            [
                "event_id", "event_type", "occurred_at", "data.id", "data.status"
            ],
            [SourcePreset.StdWebhooks] =
            [
                "type", "timestamp", "data.id", "data.status"
            ]
        };

    // Stage 1: Secret keys & inline tokens
    [GeneratedRegex(
        @"^(?:authorization|api[_-]?key|token|secret|password|cookie)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeyRegex();

    [GeneratedRegex(
        @"(?:Bearer\s+[A-Za-z0-9\-._~+/]+=*|sk-[A-Za-z0-9_\-]{10,}|ghp_[A-Za-z0-9]{20,}|AKIA[0-9A-Z]{16})",
        RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex InlineTokenRegex();

    // Stage 2: URL query secrets
    [GeneratedRegex(
        @"([?&](?:token|key|secret|sig|auth)=)([^&#\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex UrlQuerySecretRegex();

    // Stage 3: Candidate 13-19 digit sequences (optionally separated by single space/hyphen), checked with boundaries + Luhn
    [GeneratedRegex(
        @"(?:\d[ -]?){12,18}\d",
        RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex CardCandidateRegex();

    // Stage 4: Emails
    [GeneratedRegex(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
        RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    public ScrubResult Scrub(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var bytes = Encoding.UTF8.GetBytes(json);
        return ExtractAndScrub(bytes, SourcePreset.Generic, allowlistPaths: null);
    }

    public ScrubResult ExtractAndScrub(
        ReadOnlyMemory<byte> rawJsonUtf8,
        SourcePreset preset,
        IReadOnlyList<string>? allowlistPaths = null)
    {
        using var doc = JsonDocument.Parse(rawJsonUtf8, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
        var root = doc.RootElement;

        var sourceLabel = ExtractSourceLabel(root, preset);
        var extractedEventId = ExtractEventId(root, preset);

        var effectiveAllowlist = ResolveAllowlist(preset, allowlistPaths);
        JsonNode? targetNode;
        if (root.ValueKind == JsonValueKind.Object && effectiveAllowlist is { Count: > 0 })
        {
            targetNode = ExtractAllowlistedObject(root, effectiveAllowlist);
        }
        else
        {
            targetNode = JsonNode.Parse(root.GetRawText());
        }

        var wasTruncated = false;
        var redactions = 0;

        if (targetNode is not null)
        {
            targetNode = ScrubNode(targetNode, propertyName: null, ref wasTruncated, ref redactions);
            if (preset == SourcePreset.Stripe && targetNode is JsonObject rootObj)
            {
                EnrichStripeAmounts(rootObj);
            }
        }

        var cleanedJson = targetNode?.ToJsonString() ?? "null";
        return new ScrubResult(cleanedJson, wasTruncated, redactions, sourceLabel, extractedEventId);
    }

    private static void EnrichStripeAmounts(JsonObject root)
    {
        if (root["data"] is not JsonObject dataObj || dataObj["object"] is not JsonObject obj)
        {
            return;
        }

        var currencyRaw = obj["currency"] is JsonValue curVal && curVal.TryGetValue<string>(out var curStr)
            ? curStr.Trim()
            : string.Empty;
        var currency = string.IsNullOrWhiteSpace(currencyRaw) ? "usd" : currencyRaw;
        var currencyUpper = currency.ToUpperInvariant();
        var isZeroDecimal = StripeZeroDecimalCurrencies.Contains(currency);

        foreach (var field in StripeAmountFields)
        {
            if (obj[field] is not JsonValue numVal)
            {
                continue;
            }

            decimal rawAmount;
            if (numVal.TryGetValue<long>(out var l))
            {
                rawAmount = l;
            }
            else if (numVal.TryGetValue<decimal>(out var d))
            {
                rawAmount = d;
            }
            else
            {
                continue;
            }

            var formatted = isZeroDecimal
                ? $"{rawAmount.ToString("0", System.Globalization.CultureInfo.InvariantCulture)} {currencyUpper}"
                : $"{(rawAmount / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} {currencyUpper}";

            obj[$"{field}_formatted"] = formatted;
        }
    }

    public static IReadOnlyList<string> GetDefaultAllowlist(SourcePreset preset) =>
        DefaultAllowlists.TryGetValue(preset, out var paths) ? paths : [];

    private static IReadOnlyList<string>? ResolveAllowlist(SourcePreset preset, IReadOnlyList<string>? custom)
    {
        if (custom is { Count: > 0 })
        {
            return custom;
        }

        return DefaultAllowlists.TryGetValue(preset, out var defaults) ? defaults : null;
    }

    private static JsonObject ExtractAllowlistedObject(JsonElement root, IReadOnlyList<string> allowlistPaths)
    {
        var result = new JsonObject();

        foreach (var rawPath in allowlistPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            var path = rawPath.Trim().TrimStart('.');
            var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || !TryResolveElement(root, segments, out var found))
            {
                continue;
            }

            SetNestedValue(result, segments, JsonNode.Parse(found.GetRawText()));
        }

        return result;
    }

    private static bool TryResolveElement(JsonElement root, string[] segments, out JsonElement element)
    {
        var current = root;
        foreach (var segment in segments)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out var next))
            {
                element = default;
                return false;
            }

            current = next;
        }

        element = current;
        return true;
    }

    private static void SetNestedValue(JsonObject root, string[] segments, JsonNode? value)
    {
        var current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var segment = segments[i];
            if (current[segment] is not JsonObject child)
            {
                child = new JsonObject();
                current[segment] = child;
            }

            current = child;
        }

        current[segments[^1]] = value;
    }

    private static JsonNode? ScrubNode(JsonNode node, string? propertyName, ref bool wasTruncated, ref int redactions)
    {
        // Stage 1a: Secret-named object properties
        if (propertyName is not null && SecretKeyRegex().IsMatch(propertyName))
        {
            redactions++;
            return JsonValue.Create("[REDACTED_SECRET]");
        }

        switch (node)
        {
            case JsonObject obj:
                var keys = obj.Select(kvp => kvp.Key).ToList();
                foreach (var key in keys)
                {
                    var child = obj[key];
                    if (child is null)
                    {
                        continue;
                    }

                    obj[key] = ScrubNode(child, key, ref wasTruncated, ref redactions);
                }

                return obj;

            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    var item = arr[i];
                    if (item is null)
                    {
                        continue;
                    }

                    arr[i] = ScrubNode(item, propertyName: null, ref wasTruncated, ref redactions);
                }

                return arr;

            case JsonValue val when val.TryGetValue<string>(out var str):
                var scrubbed = ScrubString(str, ref wasTruncated, ref redactions);
                return JsonValue.Create(scrubbed);

            default:
                return node;
        }
    }

    private static string ScrubString(string input, ref bool wasTruncated, ref int redactions)
    {
        // Truncate oversized strings FIRST (anti-ReDoS)
        var s = input;
        if (s.Length > MaxStringLength)
        {
            s = s[..MaxStringLength];
            wasTruncated = true;
        }

        // Stage 1b: Inline tokens (Bearer / sk- / ghp_ / AKIA)
        var localRedactions = 0;
        s = InlineTokenRegex().Replace(s, _ =>
        {
            localRedactions++;
            return "[REDACTED_TOKEN]";
        });

        // Stage 2: URL query secrets (token|key|secret|sig|auth)
        s = UrlQuerySecretRegex().Replace(s, match =>
        {
            localRedactions++;
            return $"{match.Groups[1].Value}[REDACTED]";
        });

        // Stage 3: 13-19 digit sequences passing Luhn checksum -> [REDACTED_CC]
        var snapshot = s;
        s = CardCandidateRegex().Replace(snapshot, match =>
        {
            var start = match.Index;
            var end = start + match.Length;
            if ((start > 0 && IsWordChar(snapshot[start - 1])) ||
                (end < snapshot.Length && IsWordChar(snapshot[end])))
            {
                return match.Value;
            }

            if (PassesLuhn(match.ValueSpan))
            {
                localRedactions++;
                return "[REDACTED_CC]";
            }

            return match.Value;
        });

        // Stage 4: Emails -> [REDACTED_EMAIL]
        s = EmailRegex().Replace(s, _ =>
        {
            localRedactions++;
            return "[REDACTED_EMAIL]";
        });

        redactions += localRedactions;
        return s;
    }

    private static bool IsWordChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c == '_';

    public static bool PassesLuhn(ReadOnlySpan<char> candidate)
    {
        Span<int> digits = stackalloc int[19];
        var count = 0;

        foreach (var ch in candidate)
        {
            if (ch is ' ' or '-')
            {
                continue;
            }

            if (ch is < '0' or > '9')
            {
                return false;
            }

            if (count >= 19)
            {
                return false;
            }

            digits[count++] = ch - '0';
        }

        if (count is < 13 or > 19)
        {
            return false;
        }

        var sum = 0;
        var doubleNext = false;
        for (var i = count - 1; i >= 0; i--)
        {
            var d = digits[i];
            if (doubleNext)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            doubleNext = !doubleNext;
        }

        return sum % 10 == 0;
    }

    private static string? ExtractSourceLabel(JsonElement root, SourcePreset preset)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return preset switch
        {
            SourcePreset.Stripe => TryGetString(root, "type"),
            SourcePreset.Paddle => TryGetString(root, "event_type"),
            SourcePreset.GitHub => TryGetString(root, "action"),
            SourcePreset.Sentry => TryGetString(root, "action"),
            SourcePreset.StdWebhooks => TryGetString(root, "type"),
            _ => TryGetString(root, "type") ?? TryGetString(root, "event_type") ?? TryGetString(root, "action")
        };
    }

    private static string? ExtractEventId(JsonElement root, SourcePreset preset)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return preset switch
        {
            SourcePreset.Stripe => TryGetString(root, "id"),
            SourcePreset.Paddle => TryGetString(root, "event_id"),
            _ => null
        };
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
