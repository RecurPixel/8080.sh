using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Eighty80.Web.Services;

public sealed record DemoScoreResult(float Score, string Reason, int LatencyMs);

/// <summary>
/// Zero-I/O heuristic demo scorer for the public playground when no live Decision AI key is configured.
/// Evaluates the exact submitted scrubbed JSON and plain-English rule text — never static preset keys.
/// </summary>
public static partial class PlaygroundDemoScorer
{
    [GeneratedRegex(@"\$\s*(?<amount>\d+(?:\.\d{1,2})?)", RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex DollarThresholdRegex();

    [GeneratedRegex(@"[a-z0-9_]{3,}", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex WordTokenRegex();

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "are", "was", "were", "has", "have",
        "did", "does", "any", "over", "under", "more", "than", "when", "into", "about", "true", "false",
        "yes", "not", "our", "you", "your", "event", "webhook", "payload", "issue", "report", "affecting"
    };

    public static DemoScoreResult Score(string ruleText, string scrubbedJson)
    {
        var sw = Stopwatch.StartNew();
        var rule = (ruleText ?? string.Empty).Trim().ToLowerInvariant();
        var text = ExtractSearchableText(scrubbedJson, out var amountCents, out var amountDollars, out var eventType, out var level);
        var hay = text.ToLowerInvariant();

        // 1. Payment / money rules
        if (ContainsAny(rule, "payment", "charge", "invoice", "refund", "payout", "amount", "$", "billing", "subscription"))
        {
            var ruleWantsFailure = ContainsAny(rule, "fail", "declin", "past_due", "unpaid", "disput", "chargeback", "cancel");
            var isFailed = ContainsAny(hay, "failed", "declin", "past_due", "unpaid", "disput", "insufficient", "requires_payment_method", "canceled") ||
                           ContainsAny(eventType, "payment_failed", "failed", "canceled");
            var isSucceeded = ContainsAny(hay, "succeeded", "paid", "complete") && !isFailed;
            var thresholdDollars = ParseDollarThreshold(rule);
            var effectiveDollars = amountDollars ?? (amountCents.HasValue ? amountCents.Value / 100.0 : null);

            if (ruleWantsFailure)
            {
                if (isSucceeded)
                {
                    return Finish(0.08f, "Payment succeeded rather than failing.", sw);
                }

                if (isFailed)
                {
                    if (thresholdDollars.HasValue && effectiveDollars.HasValue)
                    {
                        if (effectiveDollars.Value >= thresholdDollars.Value)
                        {
                            return Finish(0.93f, $"Failed payment (${effectiveDollars.Value:0.##}) meets the ${thresholdDollars.Value:0.##} threshold.", sw);
                        }

                        var ratio = effectiveDollars.Value / thresholdDollars.Value;
                        if (ratio >= 0.5)
                        {
                            return Finish(0.58f, $"Failed payment (${effectiveDollars.Value:0.##}) is near the ${thresholdDollars.Value:0.##} threshold.", sw);
                        }

                        return Finish(0.14f, $"Failed payment (${effectiveDollars.Value:0.##}) is well below ${thresholdDollars.Value:0.##}.", sw);
                    }

                    return Finish(0.91f, "Payment failure detected matching the rule.", sw);
                }

                if (thresholdDollars.HasValue && effectiveDollars.HasValue && effectiveDollars.Value >= thresholdDollars.Value)
                {
                    return Finish(0.56f, "Amount meets threshold, but failure status is ambiguous.", sw);
                }

                return Finish(0.12f, "No payment failure detected in payload.", sw);
            }
        }

        // 2. Crash / outage / production error rules
        if (ContainsAny(rule, "crash", "outage", "production", "down", "fatal", "customer", "error", "exception", "500"))
        {
            var isNoise = ContainsAny(hay, "resizeobserver", "hydration", "debug", "ignored", "non-critical", "bot", "script error", "cancelled");
            var isFatal = level is "fatal" or "critical" ||
                          ContainsAny(hay, "npgsqlexception", "outofmemory", "pool exhausted", "timeoutexception", "502", "503", "crash", "checkout down", "outage");
            var isWarning = level is "warning" or "warn" or "info";
            var isError = level is "error";

            if (isNoise)
            {
                return Finish(0.09f, "Client-side or benign warning noise; does not indicate a customer outage.", sw);
            }

            if (isFatal)
            {
                return Finish(0.90f, "High-severity backend or checkout error affecting production traffic.", sw);
            }

            if (isError)
            {
                return Finish(0.61f, "Error-level event without clear outage scope; routed to Review.", sw);
            }

            if (isWarning)
            {
                return Finish(0.13f, "Warning-level event does not match a production crash.", sw);
            }
        }

        // 3. Security / credential leak rules
        if (ContainsAny(rule, "secret", "credential", "leaked", "security", "vulnerability", "cve", "token", "key", "auth"))
        {
            var isFeatureOrNoise = ContainsAny(hay, "feature request", "enhancement", "typo", "dark mode", "documentation", "readme", "docs");
            var hasLeak = ContainsAny(hay, "[redacted_secret]", "leaked", "exposed", "api key", "secret", "credential", "cve-", "vulnerability", "advisory", "openssl", "auth bypass", "security");

            if (hasLeak && !isFeatureOrNoise)
            {
                return Finish(0.92f, "Security advisory or credential-leak signal detected.", sw);
            }

            if (isFeatureOrNoise)
            {
                return Finish(0.07f, "Routine feature request or documentation item; no security risk.", sw);
            }

            return Finish(0.55f, "Insufficient signal to confirm or rule out a security issue.", sw);
        }

        // 4. Generic token overlap fallback for custom plain-English rules
        var ruleTokens = WordTokenRegex().Matches(rule)
            .Select(m => m.Value)
            .Where(t => !StopWords.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ruleTokens.Length == 0)
        {
            return Finish(0.55f, "Rule is broad; add a concrete condition or threshold.", sw);
        }

        var matched = ruleTokens.Count(t => hay.Contains(t, StringComparison.OrdinalIgnoreCase));
        var overlap = (double)matched / ruleTokens.Length;

        if (overlap >= 0.5)
        {
            var score = (float)Math.Clamp(0.84 + overlap * 0.10, 0.84, 0.94);
            return Finish(score, $"Matched {matched}/{ruleTokens.Length} key terms from the rule.", sw);
        }

        if (overlap > 0)
        {
            return Finish(0.59f, $"Partial match ({matched}/{ruleTokens.Length} key terms); routed to Review.", sw);
        }

        return Finish(0.11f, "Payload did not match terms in the rule.", sw);
    }

    private static DemoScoreResult Finish(float score, string reason, Stopwatch sw)
    {
        sw.Stop();
        var clamped = Math.Clamp(MathF.Round(score, 2), 0.01f, 0.99f);
        var simulatedMs = Math.Max(18, (int)sw.ElapsedMilliseconds + 24);
        return new DemoScoreResult(clamped, reason, simulatedMs);
    }

    private static double? ParseDollarThreshold(string rule)
    {
        var match = DollarThresholdRegex().Match(rule);
        if (!match.Success)
        {
            return null;
        }

        return double.TryParse(match.Groups["amount"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;
    }

    private static bool ContainsAny(string input, params string[] terms)
    {
        foreach (var term in terms)
        {
            if (input.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractSearchableText(
        string json,
        out long? amountCents,
        out double? amountDollars,
        out string eventType,
        out string level)
    {
        amountCents = null;
        amountDollars = null;
        eventType = string.Empty;
        level = string.Empty;

        var parts = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            Walk(doc.RootElement, string.Empty, parts, ref amountCents, ref amountDollars, ref eventType, ref level);
        }
        catch (JsonException)
        {
            return json;
        }

        return string.Join(' ', parts);
    }

    private static void Walk(
        JsonElement el,
        string propName,
        List<string> parts,
        ref long? amountCents,
        ref double? amountDollars,
        ref string eventType,
        ref string level)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in el.EnumerateObject())
                {
                    parts.Add(prop.Name);
                    Walk(prop.Value, prop.Name, parts, ref amountCents, ref amountDollars, ref eventType, ref level);
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray())
                {
                    Walk(item, propName, parts, ref amountCents, ref amountDollars, ref eventType, ref level);
                }
                break;

            case JsonValueKind.String:
                var s = el.GetString() ?? string.Empty;
                parts.Add(s);
                if (propName.Equals("type", StringComparison.OrdinalIgnoreCase) ||
                    propName.Equals("event_type", StringComparison.OrdinalIgnoreCase))
                {
                    eventType = s.ToLowerInvariant();
                }
                else if (propName.Equals("level", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("severity", StringComparison.OrdinalIgnoreCase))
                {
                    level = s.ToLowerInvariant();
                }
                break;

            case JsonValueKind.Number:
                parts.Add(el.GetRawText());
                if (el.TryGetInt64(out var lVal))
                {
                    if (propName.Equals("amount_due", StringComparison.OrdinalIgnoreCase) ||
                        propName.Equals("amount", StringComparison.OrdinalIgnoreCase))
                    {
                        amountCents = lVal;
                    }
                }
                else if (el.TryGetDouble(out var dVal))
                {
                    if (propName.Equals("amount_usd", StringComparison.OrdinalIgnoreCase) ||
                        propName.Equals("amount_dollars", StringComparison.OrdinalIgnoreCase))
                    {
                        amountDollars = dVal;
                    }
                }
                break;
        }
    }
}
