using System.Text;
using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Web.Services;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Endpoints;

public sealed record PlaygroundRunRequest(
    string? Preset,
    string? RuleText,
    string? PayloadJson,
    string? TurnstileToken,
    string? RuleMode = null);

public sealed record PlaygroundFieldSummary(string Key, string Value);

public static class PlaygroundEndpoints
{
    public const string DemoSimulationNote =
        "Simulated demo score. Set a Cloudflare Clef-Flash, TypeSafe Jev, OpenRouter, or Ollama key to run live decision models.";

    public static IEndpointRouteBuilder MapPlaygroundEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/playground/run", HandleRunAsync)
            .RequireRateLimiting("playground");
        return app;
    }

    private static async Task<IResult> HandleRunAsync(
        PlaygroundRunRequest request,
        HttpContext httpContext,
        TurnstileValidator turnstile,
        PlaygroundSpendCap spendCap,
        IPiiScrubber scrubber,
        RulesDecisionEngine rulesEngine,
        IDecisionEngineResolver engineResolver,
        DailyAiTokenBudget dailyAiBudget,
        IOptions<DecisionAiOptions> decisionOptions,
        IOptions<EditionOptions> editionOptions,
        CancellationToken ct)
    {
        var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString();
        var tv = await turnstile.ValidateAsync(request.TurnstileToken, remoteIp, ct);
        if (!tv.IsValid)
        {
            return Results.BadRequest(new { error = tv.Error ?? "Challenge failed." });
        }

        if (!spendCap.TryConsume())
        {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        var ruleText = request.RuleText?.Trim() ?? string.Empty;
        if (ruleText.Length is < 1 or > 200)
        {
            return Results.BadRequest(new { error = "Rule must be between 1 and 200 characters." });
        }

        var rawPayload = string.IsNullOrWhiteSpace(request.PayloadJson) ? "{}" : request.PayloadJson;
        if (Encoding.UTF8.GetByteCount(rawPayload) > 32_768)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var preset = ParseSourcePreset(request.Preset);

        ScrubResult scrubbed;
        try
        {
            scrubbed = scrubber.ExtractAndScrub(Encoding.UTF8.GetBytes(rawPayload), preset);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "Invalid JSON payload or nesting depth exceeded (max 16)." });
        }

        var effectiveMode = ResolveRuleMode(request.RuleMode, ruleText);
        var decisionReq = new DecisionRequest(ruleText, scrubbed.CleanedJson, preset.ToString().ToLowerInvariant());

        float score;
        int latencyMs;
        string provider;
        bool isSimulated;
        string? simulationNote = null;
        string reason;

        if (effectiveMode == "rules")
        {
            var result = await rulesEngine.ScoreAsync(decisionReq, byok: null, ct);
            score = result.Score ?? 0f;
            latencyMs = result.LatencyMs;
            provider = RulesDecisionEngine.Key;
            isSimulated = false;
            reason = score >= 0.80f
                ? "Deterministic rule matched the submitted payload."
                : "Deterministic rule evaluated to false for this payload.";
        }
        else if (TryResolveLiveAiProvider(decisionOptions.Value, editionOptions.Value, out var liveKey, out var byok))
        {
            var isManaged = DailyAiTokenBudget.IsManagedProvider(liveKey, byok is not null);
            if (isManaged && !dailyAiBudget.HasBudget())
            {
                var demo = PlaygroundDemoScorer.Score(ruleText, scrubbed.CleanedJson);
                score = demo.Score;
                latencyMs = demo.LatencyMs;
                provider = "demo";
                isSimulated = true;
                simulationNote = DemoSimulationNote;
                reason = demo.Reason;
            }
            else
            {
                var engine = engineResolver.Resolve(liveKey);
                var result = await engine.ScoreAsync(decisionReq, byok, ct);
                if (isManaged)
                {
                    dailyAiBudget.RecordTokens(result.TokensIn);
                }

                if (result.Score is not float liveScore || result.Degraded)
                {
                    var demo = PlaygroundDemoScorer.Score(ruleText, scrubbed.CleanedJson);
                    score = demo.Score;
                    latencyMs = demo.LatencyMs;
                    provider = "demo";
                    isSimulated = true;
                    simulationNote = DemoSimulationNote;
                    reason = demo.Reason;
                }
                else
                {
                    score = Math.Clamp(liveScore, 0f, 1f);
                    latencyMs = result.LatencyMs;
                    provider = result.ModelId;
                    isSimulated = false;
                    reason = $"Scored live by {result.ModelId}.";
                }
            }
        }
        else
        {
            var demo = PlaygroundDemoScorer.Score(ruleText, scrubbed.CleanedJson);
            score = demo.Score;
            latencyMs = demo.LatencyMs;
            provider = "demo";
            isSimulated = true;
            simulationNote = DemoSimulationNote;
            reason = demo.Reason;
        }

        const float threshold = 0.80f;
        const float reviewFloor = 0.45f;
        var route = score >= threshold
            ? "forwarded"
            : score >= reviewFloor
                ? "review"
                : "quarantined";

        var verdict = route switch
        {
            "forwarded" => $"Score {score:0.00}. This event would be sent to your destination.",
            "review" => $"Score {score:0.00}. This event lands in the Review band for triage.",
            _ => $"Score {score:0.00}. This event would be logged in the 48-hour Quarantine Log."
        };

        var summaryFields = ExtractSummaryFields(scrubbed.CleanedJson, 5);
        var sourceLabel = string.IsNullOrWhiteSpace(scrubbed.ExtractedSourceLabel)
            ? preset.ToString().ToLowerInvariant()
            : scrubbed.ExtractedSourceLabel;

        var rawPaths = CollectLeafPaths(rawPayload);
        var scrubbedPaths = CollectLeafPaths(scrubbed.CleanedJson);
        var filteredFieldCount = rawPaths.Count(p => !scrubbedPaths.Contains(p));

        return Results.Ok(new
        {
            score,
            route,
            threshold,
            reviewFloor,
            latencyMs,
            provider,
            isSimulated,
            simulationNote,
            ruleMode = effectiveMode,
            verdict,
            reason,
            sourceLabel,
            summaryFields,
            vagueWarning = VagueRuleDetector.Check(ruleText),
            cleanedPayload = scrubbed.CleanedJson,
            redactionCount = scrubbed.RedactionCount,
            filteredFieldCount
        });
    }

    private static HashSet<string> CollectLeafPaths(string json)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            CollectPaths(doc.RootElement, string.Empty, paths);
        }
        catch (JsonException)
        {
            // Ignore malformed JSON here (already handled by scrubber)
        }

        return paths;
    }

    private static void CollectPaths(JsonElement el, string prefix, HashSet<string> paths)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                var key = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                CollectPaths(prop.Value, key, paths);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var item in el.EnumerateArray())
            {
                CollectPaths(item, $"{prefix}[{idx++}]", paths);
            }
        }
        else if (!string.IsNullOrEmpty(prefix))
        {
            paths.Add(prefix);
        }
    }

    private static SourcePreset ParseSourcePreset(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return SourcePreset.Generic;
        }

        var normalized = raw.Trim().ToLowerInvariant();
        if (normalized.StartsWith("stripe", StringComparison.Ordinal)) return SourcePreset.Stripe;
        if (normalized.StartsWith("sentry", StringComparison.Ordinal)) return SourcePreset.Sentry;
        if (normalized.StartsWith("github", StringComparison.Ordinal)) return SourcePreset.GitHub;
        if (normalized.StartsWith("paddle", StringComparison.Ordinal)) return SourcePreset.Paddle;
        if (normalized.StartsWith("stdwebhooks", StringComparison.Ordinal) || normalized.StartsWith("svix", StringComparison.Ordinal)) return SourcePreset.StdWebhooks;
        if (normalized.StartsWith("notify", StringComparison.Ordinal)) return SourcePreset.Notify;

        return Enum.TryParse<SourcePreset>(normalized, ignoreCase: true, out var parsed)
            ? parsed
            : SourcePreset.Generic;
    }

    private static string ResolveRuleMode(string? requestedMode, string ruleText)
    {
        var mode = requestedMode?.Trim().ToLowerInvariant();
        if (mode is "rules" or "deterministic" or "deterministic_path")
        {
            return "rules";
        }

        if (mode is "ai" or "ai_bool")
        {
            return "ai";
        }

        // Auto-detect deterministic syntax only when ruleMode was omitted (API backwards-compatibility)
        if (ruleText.Contains("==", StringComparison.Ordinal) ||
            ruleText.Contains("!=", StringComparison.Ordinal) ||
            ruleText.Contains(">=", StringComparison.Ordinal) ||
            ruleText.Contains("<=", StringComparison.Ordinal) ||
            ruleText.Contains("&&", StringComparison.Ordinal) ||
            ruleText.Contains("||", StringComparison.Ordinal) ||
            ruleText.Contains(" contains ", StringComparison.OrdinalIgnoreCase))
        {
            return "rules";
        }

        return "ai";
    }

    private static bool TryResolveLiveAiProvider(
        DecisionAiOptions options,
        EditionOptions edition,
        out string providerKey,
        out ProviderCredentials? byok)
    {
        byok = null;
        var preferred = options.DefaultProvider?.Trim().ToLowerInvariant();

        if (preferred == OllamaDecisionEngine.Key && !edition.IsCloud && !string.IsNullOrWhiteSpace(options.OllamaBaseUrl))
        {
            providerKey = OllamaDecisionEngine.Key;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(options.CloudflareAccountId) &&
            !string.IsNullOrWhiteSpace(options.CloudflareApiToken))
        {
            providerKey = ClefFlashDecisionEngine.Key;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(options.JevApiKey))
        {
            providerKey = JevDecisionEngine.Key;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(options.OpenAiApiKey) &&
            !string.IsNullOrWhiteSpace(options.OpenAiBaseUrl))
        {
            providerKey = OpenAiCompatDecisionEngine.Key;
            byok = new ProviderCredentials(options.OpenAiBaseUrl, options.OpenAiModel, options.OpenAiApiKey);
            return true;
        }

        providerKey = string.Empty;
        return false;
    }

    private static List<PlaygroundFieldSummary> ExtractSummaryFields(string scrubbedJson, int maxFields)
    {
        var list = new List<PlaygroundFieldSummary>(maxFields);
        try
        {
            using var doc = JsonDocument.Parse(scrubbedJson, new JsonDocumentOptions { MaxDepth = 16 });
            Flatten(doc.RootElement, string.Empty, list, maxFields);
        }
        catch (JsonException)
        {
            // Leave empty if payload is non-object JSON
        }

        return list;
    }

    private static void Flatten(JsonElement el, string prefix, List<PlaygroundFieldSummary> list, int maxFields)
    {
        if (list.Count >= maxFields)
        {
            return;
        }

        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                if (list.Count >= maxFields)
                {
                    return;
                }

                var key = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    Flatten(prop.Value, key, list, maxFields);
                }
                else
                {
                    var val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
                    if (val.Length > 64)
                    {
                        val = val[..61] + "...";
                    }

                    list.Add(new PlaygroundFieldSummary(key, val));
                }
            }
        }
    }
}
