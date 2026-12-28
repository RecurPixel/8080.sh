using System.Globalization;
using System.Text;
using System.Text.Json;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Eighty80.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Eighty80.Web.Endpoints;

public sealed class FeedTokenNegativeCache : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 10_000 });
    public bool IsKnownMissing(string tokenHash) => _cache.TryGetValue(tokenHash, out _);

    public void MarkMissing(string tokenHash) =>
        _cache.Set(tokenHash, true, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10),
            Size = 1
        });

    public void Dispose() => _cache.Dispose();
}

public static class FeedEndpoints
{
    public static IEndpointRouteBuilder MapFeedEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/feed/{feedToken}.json", HandleFeedAsync);
        app.MapGet("/e/{id:guid}/events/export", HandleExportAsync);
        return app;
    }

    private static async Task<IResult> HandleFeedAsync(
        string feedToken,
        string? route,
        string? since,
        HttpContext httpContext,
        AppDbContext db,
        FeedTokenNegativeCache negativeCache,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(feedToken))
        {
            return Results.NotFound();
        }

        var tokenHash = EndpointSessionService.ComputeSha256HexLower(feedToken);
        if (negativeCache.IsKnownMissing(tokenHash))
        {
            return Results.NotFound();
        }

        var endpoint = await db.Endpoints.AsNoTracking()
            .SingleOrDefaultAsync(e => e.FeedTokenHash == tokenHash, ct);

        if (endpoint is null)
        {
            negativeCache.MarkMissing(tokenHash);
            return Results.NotFound();
        }

        var now = timeProvider.GetUtcNow();
        if (endpoint.Status == EndpointStatus.Expired ||
            (endpoint.ExpiresAt.HasValue && endpoint.ExpiresAt.Value <= now))
        {
            return Results.StatusCode(StatusCodes.Status410Gone);
        }

        var query = db.Events.AsNoTracking().Where(e => e.EndpointId == endpoint.Id);
        var (filterRoutes, includeAll, normalizedRouteKey) = ParseFeedRoutes(route);
        if (!includeAll)
        {
            query = query.Where(e => filterRoutes.Contains(e.Route));
        }

        string? normalizedSince = null;
        if (!string.IsNullOrWhiteSpace(since) &&
            DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var sinceDto))
        {
            query = query.Where(e => e.ReceivedAt >= sinceDto);
            normalizedSince = sinceDto.ToString("O");
        }

        var matchedEvents = await query
            .OrderByDescending(e => e.ReceivedAt)
            .Take(JsonFeedBuilder.MaxItems)
            .ToListAsync(ct);

        var eventIds = matchedEvents.Select(e => e.Id).ToList();
        var payloads = eventIds.Count > 0
            ? await db.EventPayloads.AsNoTracking()
                .Where(p => eventIds.Contains(p.EventId))
                .GroupBy(p => p.EventId)
                .Select(g => new { EventId = g.Key, Payload = g.OrderByDescending(x => x.ReceivedAt).First().CleanedPayload })
                .ToDictionaryAsync(x => x.EventId, x => x.Payload, ct)
            : new Dictionary<Guid, string>();

        var entries = matchedEvents
            .Select(e => (e, payloads.GetValueOrDefault(e.Id)))
            .ToList();

        var qsParts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(route)) qsParts.Add($"route={Uri.EscapeDataString(normalizedRouteKey)}");
        if (normalizedSince is not null) qsParts.Add($"since={Uri.EscapeDataString(normalizedSince)}");
        var qs = qsParts.Count > 0 ? "?" + string.Join('&', qsParts) : string.Empty;

        var feedUrl = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/feed/{feedToken}.json{qs}";
        var homeUrl = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/e/{endpoint.Id:D}";
        var filterKey = $"{normalizedRouteKey}|{normalizedSince ?? ""}";
        var built = JsonFeedBuilder.Build(endpoint, entries, homeUrl, feedUrl, filterKey);

        httpContext.Response.Headers.CacheControl = "private, must-revalidate";
        httpContext.Response.Headers.ETag = built.WeakETag;

        if (httpContext.Request.Headers.TryGetValue("If-None-Match", out var ifNoneMatch) &&
            ifNoneMatch.ToString().Split(',', StringSplitOptions.TrimEntries).Any(t => t == built.WeakETag || t == "*"))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Bytes(built.JsonUtf8, JsonFeedBuilder.ContentType);
    }

    private static async Task<IResult> HandleExportAsync(
        Guid id,
        string? format,
        string? routeFilter,
        string? route,
        string? minScore,
        string? maxScore,
        string? feedbackFilter,
        string? feedback,
        string? fromDate,
        string? toDate,
        HttpContext httpContext,
        AppDbContext db,
        EndpointSessionService sessionService,
        CancellationToken ct)
    {
        if (!await sessionService.IsCookieAuthorizedAsync(httpContext, id, db, ct))
        {
            return Results.Unauthorized();
        }

        var endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, ct);
        if (endpoint is null)
        {
            return Results.NotFound();
        }

        var query = db.Events.AsNoTracking().Where(e => e.EndpointId == id);
        var activeRoute = !string.IsNullOrWhiteSpace(routeFilter) ? routeFilter : route;
        if (!string.IsNullOrWhiteSpace(activeRoute) &&
            !activeRoute.Equals("all", StringComparison.OrdinalIgnoreCase) &&
            Enum.TryParse<EventRoute>(activeRoute, ignoreCase: true, out var routeEnum))
        {
            query = query.Where(e => e.Route == routeEnum);
        }

        if (!string.IsNullOrWhiteSpace(minScore) &&
            float.TryParse(minScore, NumberStyles.Float, CultureInfo.InvariantCulture, out var minVal))
        {
            query = query.Where(e => e.Score >= minVal);
        }

        if (!string.IsNullOrWhiteSpace(maxScore) &&
            float.TryParse(maxScore, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxVal))
        {
            query = query.Where(e => e.Score <= maxVal);
        }

        var activeFeedback = !string.IsNullOrWhiteSpace(feedbackFilter) ? feedbackFilter : feedback;
        if (!string.IsNullOrWhiteSpace(activeFeedback))
        {
            query = activeFeedback == "none"
                ? query.Where(e => e.Feedback == null)
                : query.Where(e => e.Feedback == activeFeedback);
        }

        if (!string.IsNullOrWhiteSpace(fromDate) &&
            DateOnly.TryParse(fromDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fromVal))
        {
            var fromDt = new DateTimeOffset(fromVal.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero);
            query = query.Where(e => e.ReceivedAt >= fromDt);
        }

        if (!string.IsNullOrWhiteSpace(toDate) &&
            DateOnly.TryParse(toDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var toVal))
        {
            var toDt = new DateTimeOffset(toVal.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero);
            query = query.Where(e => e.ReceivedAt < toDt);
        }

        var events = await query
            .OrderByDescending(e => e.ReceivedAt)
            .Take(500)
            .ToListAsync(ct);

        var eventIds = events.Select(e => e.Id).ToList();
        var payloads = eventIds.Count > 0
            ? await db.EventPayloads.AsNoTracking()
                .Where(p => eventIds.Contains(p.EventId))
                .GroupBy(p => p.EventId)
                .Select(g => new { EventId = g.Key, Payload = g.OrderByDescending(x => x.ReceivedAt).First().CleanedPayload })
                .ToDictionaryAsync(x => x.EventId, x => x.Payload, ct)
            : new Dictionary<Guid, string>();

        var isCsv = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);
        var slugSafe = string.Concat(endpoint.Slug.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
        if (string.IsNullOrEmpty(slugSafe)) slugSafe = "events";

        if (isCsv)
        {
            var sb = new StringBuilder();
            sb.AppendLine("id,received_at,source_label,route,score,rule_version,ai_provider,decision_ms,feedback,cleaned_payload");
            foreach (var ev in events)
            {
                var p = payloads.GetValueOrDefault(ev.Id) ?? string.Empty;
                sb.AppendLine(string.Join(',',
                    CsvEscape(ev.Id.ToString("D")),
                    CsvEscape(ev.ReceivedAt.ToUniversalTime().ToString("O")),
                    CsvEscape(ev.SourceLabel),
                    CsvEscape(ev.Route.ToString().ToLowerInvariant()),
                    ev.Score.HasValue ? ev.Score.Value.ToString("0.0000", CultureInfo.InvariantCulture) : string.Empty,
                    ev.RuleVersion.ToString(CultureInfo.InvariantCulture),
                    CsvEscape(ev.AiProviderUsed ?? string.Empty),
                    ev.DecisionMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    CsvEscape(ev.Feedback ?? string.Empty),
                    CsvEscape(p)));
            }

            return Results.File(
                Encoding.UTF8.GetBytes(sb.ToString()),
                "text/csv; charset=utf-8",
                fileDownloadName: $"8080-{slugSafe}-events.csv");
        }

        var rows = events.Select(ev => new
        {
            id = ev.Id,
            receivedAt = ev.ReceivedAt.ToUniversalTime(),
            sourceLabel = ev.SourceLabel,
            route = ev.Route.ToString().ToLowerInvariant(),
            score = ev.Score,
            ruleVersion = ev.RuleVersion,
            aiProvider = ev.AiProviderUsed,
            decisionMs = ev.DecisionMs,
            feedback = ev.Feedback,
            cleanedPayload = payloads.GetValueOrDefault(ev.Id)
        }).ToList();

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(new { endpointId = id, slug = endpoint.Slug, count = rows.Count, events = rows });
        return Results.File(
            jsonBytes,
            "application/json; charset=utf-8",
            fileDownloadName: $"8080-{slugSafe}-events.json");
    }

    private static (EventRoute[] Routes, bool IncludeAll, string NormalizedKey) ParseFeedRoutes(string? routeParam)
    {
        if (string.IsNullOrWhiteSpace(routeParam))
        {
            return ([EventRoute.Forwarded, EventRoute.Review, EventRoute.Unscored], false, "default");
        }

        var trimmed = routeParam.Trim().ToLowerInvariant();
        if (trimmed == "all")
        {
            return ([], true, "all");
        }

        var parsed = new List<EventRoute>();
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<EventRoute>(part, ignoreCase: true, out var r) && !parsed.Contains(r))
            {
                parsed.Add(r);
            }
        }

        if (parsed.Count == 0)
        {
            return ([EventRoute.Forwarded, EventRoute.Review, EventRoute.Unscored], false, "default");
        }

        var key = string.Join(',', parsed.Select(r => r.ToString().ToLowerInvariant()).OrderBy(x => x, StringComparer.Ordinal));
        return ([.. parsed], false, key);
    }

    private static string CsvEscape(string value)
    {
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        return value;
    }
}
