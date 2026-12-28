using System.Text;
using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Web.Services;

namespace Eighty80.Web.Endpoints;

public sealed record PlaygroundRunRequest(
    string? Preset,
    string? RuleText,
    string? PayloadJson,
    string? TurnstileToken);

public static class PlaygroundEndpoints
{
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

        var preset = Enum.TryParse<SourcePreset>(request.Preset, ignoreCase: true, out var parsed)
            ? parsed
            : SourcePreset.Generic;

        ScrubResult scrubbed;
        try
        {
            scrubbed = scrubber.ExtractAndScrub(Encoding.UTF8.GetBytes(rawPayload), preset);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "Invalid JSON payload or nesting depth exceeded (max 16)." });
        }

        var result = await rulesEngine.ScoreAsync(
            new DecisionRequest(ruleText, scrubbed.CleanedJson, preset.ToString().ToLowerInvariant()),
            byok: null,
            ct);

        const float threshold = 0.80f;
        const float reviewFloor = 0.45f;
        var score = result.Score ?? 0f;
        var route = score >= threshold
            ? "forwarded"
            : score >= reviewFloor
                ? "review"
                : "quarantined";

        return Results.Ok(new
        {
            score,
            route,
            threshold,
            reviewFloor,
            latencyMs = result.LatencyMs,
            provider = result.ModelId,
            vagueWarning = VagueRuleDetector.Check(ruleText),
            cleanedPayload = scrubbed.CleanedJson,
            redactionCount = scrubbed.RedactionCount
        });
    }
}
