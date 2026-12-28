using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Ingest;
using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Eighty80.Web.Endpoints;

public static class IngestEndpoints
{
    public const int MaxPayloadBytes = 262_144; // 256 KB

    public static IEndpointRouteBuilder MapIngestEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/in/{ingestToken}", HandleIngestAsync);
        return app;
    }

    private static async Task<IResult> HandleIngestAsync(
        string ingestToken,
        HttpContext httpContext,
        AppDbContext db,
        IngestTokenNegativeCache negativeCache,
        IPresetHmacVerifier hmacVerifier,
        IPiiScrubber piiScrubber,
        ISecretProtector secretProtector,
        IQuotaService quotaService,
        IAnalyticsCollector analyticsCollector,
        IEventStreamBroadcaster broadcaster,
        IOptions<EditionOptions> editionOptions,
        IOptions<CloudAbuseOptions> abuseOptions,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ingestToken))
        {
            return Results.NotFound(new { error = "Unknown ingest token." });
        }

        // Fast-reject oversized declared Content-Length before reading or allocating anything
        if (httpContext.Request.ContentLength is > MaxPayloadBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var tokenHash = ComputeSha256HexLower(ingestToken);
        if (negativeCache.IsKnownMissing(tokenHash))
        {
            return Results.NotFound(new { error = "Unknown ingest token." });
        }

        var endpointRow = await db.Endpoints.AsNoTracking()
            .Where(e => e.IngestTokenHash == tokenHash)
            .Select(e => new
            {
                e.Id,
                e.AccountId,
                e.HmacSecretEnc,
                e.Status,
                e.SourcePreset,
                e.AllowlistPaths,
                e.ActiveRuleVersion,
                e.ExpiresAt,
                MonthlyQuota = e.Account != null ? (int?)e.Account.MonthlyQuota : null
            })
            .SingleOrDefaultAsync(ct);

        if (endpointRow is null)
        {
            negativeCache.MarkMissing(tokenHash);
            return Results.NotFound(new { error = "Unknown ingest token." });
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (endpointRow.Status == EndpointStatus.Expired ||
            (endpointRow.ExpiresAt.HasValue && endpointRow.ExpiresAt.Value <= nowUtc))
        {
            return Results.StatusCode(StatusCodes.Status410Gone);
        }

        // Zero-LOH body read into pooled 256 KB buffer
        var buffer = ArrayPool<byte>.Shared.Rent(MaxPayloadBytes);
        try
        {
            var (totalRead, tooLarge) = await ReadBodyIntoPoolAsync(httpContext.Request.BodyReader, buffer, ct);
            if (tooLarge)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var rawBody = buffer.AsMemory(0, totalRead);
            var headers = ExtractHeaders(httpContext.Request.Headers);

            // Always decrypt & verify HMAC on raw bytes BEFORE JSON parsing
            string? idempotencyKey = null;
            if (endpointRow.HmacSecretEnc is { Length: > 0 })
            {
                var secret = secretProtector.UnprotectString(
                    endpointRow.HmacSecretEnc,
                    "endpoints",
                    endpointRow.Id,
                    "hmac_secret_enc");

                var verification = hmacVerifier.Verify(new HmacVerificationRequest(
                    endpointRow.SourcePreset,
                    rawBody,
                    secret,
                    headers,
                    nowUtc));

                if (!verification.IsValid)
                {
                    return Results.Unauthorized();
                }

                if (verification.IsPing)
                {
                    return Results.Ok(new { status = "pong" });
                }

                idempotencyKey = verification.IdempotencyKey;
            }
            else
            {
                idempotencyKey = TryExtractUnauthenticatedIdempotencyKey(endpointRow.SourcePreset, headers);
            }

            // Parse (MaxDepth=16), extract allowlist, truncate, and 4-stage scrub
            ScrubResult scrub;
            try
            {
                var customAllowlist = ParseAllowlist(endpointRow.AllowlistPaths);
                scrub = piiScrubber.ExtractAndScrub(rawBody, endpointRow.SourcePreset, customAllowlist);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid JSON payload or maximum nesting depth (16) exceeded." });
            }

            if (string.IsNullOrWhiteSpace(idempotencyKey) && !string.IsNullOrWhiteSpace(scrub.ExtractedEventId))
            {
                idempotencyKey = scrub.ExtractedEventId;
            }

            var sourceLabel = string.IsNullOrWhiteSpace(scrub.ExtractedSourceLabel)
                ? endpointRow.SourcePreset.ToString().ToLowerInvariant()
                : scrub.ExtractedSourceLabel;

            var route = EventRoute.Pending;
            if (endpointRow.Status == EndpointStatus.Paused)
            {
                route = EventRoute.Held;
            }
            else if (editionOptions.Value.IsCloud && endpointRow.AccountId.HasValue)
            {
                var monthStart = new DateOnly(nowUtc.UtcDateTime.Year, nowUtc.UtcDateTime.Month, 1);
                var quota = await quotaService.TryConsumeAsync(
                    endpointRow.AccountId.Value,
                    endpointRow.MonthlyQuota ?? 500,
                    monthStart,
                    ct);

                if (!quota.Allowed)
                {
                    route = EventRoute.Held;
                }
            }
            else if (editionOptions.Value.IsCloud && !endpointRow.AccountId.HasValue && abuseOptions.Value.AnonEventCap > 0)
            {
                var scoredCount = await db.Events.AsNoTracking()
                    .CountAsync(e => e.EndpointId == endpointRow.Id && e.Route != EventRoute.Held, ct);
                if (scoredCount >= abuseOptions.Value.AnonEventCap)
                {
                    route = EventRoute.Held;
                }
            }

            var eventId = Guid.CreateVersion7();
            var webhookEvent = new WebhookEvent
            {
                Id = eventId,
                EndpointId = endpointRow.Id,
                IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey,
                SourceLabel = sourceLabel,
                PayloadTruncated = scrub.WasTruncated,
                RuleVersion = endpointRow.ActiveRuleVersion,
                Route = route,
                ReceivedAt = nowUtc,
                UpdatedAt = nowUtc
            };

            var payload = new EventPayload
            {
                EventId = eventId,
                ReceivedAt = nowUtc,
                CleanedPayload = scrub.CleanedJson
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.Events.Add(webhookEvent);
            db.EventPayloads.Add(payload);

            if (route == EventRoute.Pending)
            {
                db.OutboxJobs.Add(new OutboxJob
                {
                    Id = Guid.CreateVersion7(),
                    DeliveryId = Guid.CreateVersion7(),
                    JobType = OutboxJobType.ScoreEvent,
                    EndpointId = endpointRow.Id,
                    EventId = eventId,
                    Status = OutboxStatus.Queued,
                    Attempts = 0,
                    MaxAttempts = 5,
                    NextRunAt = nowUtc,
                    CreatedAt = nowUtc
                });
            }

            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505", ConstraintName: "ux_events_idem" })
            {
                await tx.RollbackAsync(ct);
                return Results.Ok(new { status = "duplicate" });
            }

            if (route == EventRoute.Held)
            {
                analyticsCollector.Record(new AnalyticsSample(
                    endpointRow.Id,
                    nowUtc,
                    EventRoute.Held,
                    Score: null,
                    DecisionMs: null,
                    IncrementTotalIn: true));
            }

            broadcaster.Publish(new EventStreamMessage(
                eventId,
                endpointRow.Id,
                sourceLabel,
                route,
                Score: null,
                nowUtc));

            return Results.Accepted(value: new
            {
                eventId,
                status = route == EventRoute.Held ? "held" : "accepted"
            });
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<(int TotalRead, bool TooLarge)> ReadBodyIntoPoolAsync(
        System.IO.Pipelines.PipeReader reader,
        byte[] destination,
        CancellationToken ct)
    {
        var total = 0;

        while (true)
        {
            var result = await reader.ReadAsync(ct);
            var readBuffer = result.Buffer;

            if (total + readBuffer.Length > MaxPayloadBytes)
            {
                reader.AdvanceTo(readBuffer.End);
                return (total, true);
            }

            foreach (var segment in readBuffer)
            {
                segment.Span.CopyTo(destination.AsSpan(total));
                total += segment.Length;
            }

            reader.AdvanceTo(readBuffer.End);

            if (result.IsCompleted)
            {
                break;
            }
        }

        return (total, false);
    }

    private static string ComputeSha256HexLower(string value)
    {
        Span<byte> hash = stackalloc byte[32];
        var bytes = Encoding.UTF8.GetBytes(value);
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static Dictionary<string, string> ExtractHeaders(IHeaderDictionary headers)
    {
        var dict = new Dictionary<string, string>(headers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            dict[header.Key] = header.Value.ToString();
        }

        return dict;
    }

    private static string? TryExtractUnauthenticatedIdempotencyKey(
        SourcePreset preset,
        IReadOnlyDictionary<string, string> headers)
    {
        var key = preset switch
        {
            SourcePreset.GitHub => headers.GetValueOrDefault("X-GitHub-Delivery"),
            SourcePreset.Sentry => headers.GetValueOrDefault("Request-ID"),
            SourcePreset.StdWebhooks => headers.GetValueOrDefault("webhook-id") ?? headers.GetValueOrDefault("svix-id"),
            SourcePreset.Notify => headers.GetValueOrDefault("X-Notify-Delivery-Id"),
            _ => headers.GetValueOrDefault("Idempotency-Key")
        };

        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    private static IReadOnlyList<string>? ParseAllowlist(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]")
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
