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
        return app;
    }

    private static async Task<IResult> HandleFeedAsync(
        string feedToken,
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

        var matchedEvents = await db.Events.AsNoTracking()
            .Where(e => e.EndpointId == endpoint.Id &&
                        (e.Route == EventRoute.Forwarded ||
                         e.Route == EventRoute.Review ||
                         e.Route == EventRoute.Unscored))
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

        var feedUrl = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/feed/{feedToken}.json";
        var homeUrl = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/e/{endpoint.Id:D}";
        var built = JsonFeedBuilder.Build(endpoint, entries, homeUrl, feedUrl);

        httpContext.Response.Headers.CacheControl = "private, must-revalidate";
        httpContext.Response.Headers.ETag = built.WeakETag;

        if (httpContext.Request.Headers.TryGetValue("If-None-Match", out var ifNoneMatch) &&
            ifNoneMatch.ToString().Split(',', StringSplitOptions.TrimEntries).Any(t => t == built.WeakETag || t == "*"))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Bytes(built.JsonUtf8, JsonFeedBuilder.ContentType);
    }
}
