using System.Text.Json;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.Web.Endpoints;

public sealed record CreateEndpointRequest(
    string? Slug = null,
    string? Preset = null,
    string? RuleText = null,
    string? RuleMode = null);

public sealed record SessionExchangeRequest(string? Token);

public static class EndpointManagementEndpoints
{
    public static IEndpointRouteBuilder MapEndpointManagementEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/endpoints", HandleCreateEndpointAsync)
            .RequireRateLimiting("anon_endpoint_create");
        app.MapPost("/e/{id:guid}/session", HandleExchangeSessionAsync);
        app.MapPost("/api/v1/endpoints/{id:guid}/session", HandleExchangeSessionAsync);
        return app;
    }

    private static async Task<IResult> HandleCreateEndpointAsync(
        HttpContext httpContext,
        AppDbContext db,
        EndpointSessionService sessionService,
        IOptions<EditionOptions> editionOptions,
        TimeProvider timeProvider,
        IAntiforgery antiforgery,
        CancellationToken ct)
    {
        string? slug = null;
        string? presetRaw = null;
        string? ruleText = null;
        string? ruleModeRaw = null;
        var isForm = httpContext.Request.HasFormContentType;

        if (isForm)
        {
            try
            {
                await antiforgery.ValidateRequestAsync(httpContext);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.BadRequest(new { error = "Invalid antiforgery token." });
            }

            var form = await httpContext.Request.ReadFormAsync(ct);
            slug = form["slug"].FirstOrDefault();
            presetRaw = form["preset"].FirstOrDefault();
            ruleText = form["ruleText"].FirstOrDefault();
            ruleModeRaw = form["ruleMode"].FirstOrDefault();
        }
        else if (httpContext.Request.ContentLength is > 0)
        {
            try
            {
                var body = await httpContext.Request.ReadFromJsonAsync<CreateEndpointRequest>(cancellationToken: ct);
                slug = body?.Slug;
                presetRaw = body?.Preset;
                ruleText = body?.RuleText;
                ruleModeRaw = body?.RuleMode;
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid JSON body." });
            }
        }

        var preset = ParsePreset(presetRaw);
        var normalizedRule = string.IsNullOrWhiteSpace(ruleText)
            ? "Did a payment over $100 fail?"
            : ruleText.Trim();
        if (normalizedRule.Length > 200)
        {
            return Results.BadRequest(new { error = "Rule text must be 200 characters or fewer." });
        }

        var now = timeProvider.GetUtcNow();
        var endpointId = Guid.CreateVersion7();
        var ingestToken = EndpointSessionService.GenerateOpaqueToken("ing");
        var manageToken = EndpointSessionService.GenerateOpaqueToken("mng");
        var feedToken = EndpointSessionService.GenerateOpaqueToken("fed");

        var finalSlug = string.IsNullOrWhiteSpace(slug)
            ? $"ep-{endpointId.ToString("N")[^8..]}"
            : slug.Trim();

        Guid? ownerAccountId = null;
        if (editionOptions.Value.IsCloud &&
            CloudMagicLinkService.TryGetAccountId(httpContext.User, out var cloudAccountId))
        {
            ownerAccountId = cloudAccountId;
        }

        var endpoint = new Endpoint
        {
            Id = endpointId,
            AccountId = ownerAccountId,
            Slug = finalSlug,
            IngestTokenHash = EndpointSessionService.ComputeSha256HexLower(ingestToken),
            ManageTokenHash = EndpointSessionService.ComputeSha256HexLower(manageToken),
            FeedTokenHash = EndpointSessionService.ComputeSha256HexLower(feedToken),
            Status = EndpointStatus.Active,
            SourcePreset = preset,
            AllowlistPaths = "[]",
            Threshold = 0.80f,
            ReviewFloor = 0.45f,
            MaxAlertsPerMin = 10,
            AiProvider = "default",
            ActiveRuleVersion = 1,
            ExpiresAt = editionOptions.Value.IsCloud && !ownerAccountId.HasValue ? now.AddHours(24) : null,
            CreatedAt = now
        };

        var resolvedRuleMode = ruleModeRaw?.Trim().ToLowerInvariant() switch
        {
            "rules" or "deterministic" or "deterministic_path" => "deterministic_path",
            "ai" or "ai_bool" => "ai_bool",
            _ => "ai_bool"
        };

        var rule = new EndpointRule
        {
            EndpointId = endpointId,
            Version = 1,
            RuleText = normalizedRule,
            RuleMode = resolvedRuleMode,
            CreatedAt = now
        };

        db.Endpoints.Add(endpoint);
        db.EndpointRules.Add(rule);
        await db.SaveChangesAsync(ct);

        if (isForm)
        {
            sessionService.IssueOneTimeTokensCookie(httpContext, endpointId, ingestToken, feedToken);
            return Results.Redirect($"/e/{endpointId:D}#{manageToken}", permanent: false);
        }

        return Results.Created(
            $"/e/{endpointId:D}",
            new
            {
                id = endpointId,
                slug = finalSlug,
                sourcePreset = preset.ToString().ToLowerInvariant(),
                expiresAt = endpoint.ExpiresAt,
                ingestToken,
                manageToken,
                feedToken,
                ingestUrl = $"/in/{ingestToken}",
                feedUrl = $"/feed/{feedToken}.json",
                manageUrl = $"/e/{endpointId:D}#{manageToken}"
            });
    }

    private static async Task<IResult> HandleExchangeSessionAsync(
        Guid id,
        SessionExchangeRequest request,
        HttpContext httpContext,
        AppDbContext db,
        EndpointSessionService sessionService,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request?.Token))
        {
            return Results.Unauthorized();
        }

        var candidateHash = EndpointSessionService.ComputeSha256HexLower(request.Token.Trim());
        var dbHash = await db.Endpoints.AsNoTracking()
            .Where(e => e.Id == id)
            .Select(e => e.ManageTokenHash)
            .SingleOrDefaultAsync(ct);

        if (dbHash is null || !EndpointSessionService.FixedTimeHashEquals(dbHash, candidateHash))
        {
            return Results.Unauthorized();
        }

        sessionService.IssueSessionCookie(httpContext, id, dbHash);
        return Results.Ok(new { ok = true, endpointId = id });
    }

    private static SourcePreset ParsePreset(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return SourcePreset.Stripe;
        }

        return Enum.TryParse<SourcePreset>(raw.Trim(), ignoreCase: true, out var preset)
            ? preset
            : SourcePreset.Generic;
    }
}
