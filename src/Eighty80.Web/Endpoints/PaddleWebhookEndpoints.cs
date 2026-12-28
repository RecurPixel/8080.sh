using System.Buffers;
using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Billing;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Endpoints;

public static class PaddleWebhookEndpoints
{
    public const int MaxPayloadBytes = 262_144;

    public static IEndpointRouteBuilder MapPaddleWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/billing/paddle/webhook", HandleWebhookAsync);
        return app;
    }

    private static async Task<IResult> HandleWebhookAsync(
        HttpContext httpContext,
        IOptions<EditionOptions> editionOptions,
        IOptions<PaddleBillingOptions> paddleOptions,
        IPresetHmacVerifier hmacVerifier,
        PaddleWebhookProcessor processor,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        // Active only in Cloud edition
        if (!editionOptions.Value.BillingEnabled)
        {
            return Results.NotFound();
        }

        var secret = paddleOptions.Value.WebhookSecret;
        if (string.IsNullOrWhiteSpace(secret))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (httpContext.Request.ContentLength is > MaxPayloadBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(MaxPayloadBytes);
        try
        {
            var total = 0;
            var reader = httpContext.Request.BodyReader;
            while (true)
            {
                var readResult = await reader.ReadAsync(ct);
                var readBuffer = readResult.Buffer;
                if (total + readBuffer.Length > MaxPayloadBytes)
                {
                    reader.AdvanceTo(readBuffer.End);
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }

                foreach (var segment in readBuffer)
                {
                    segment.Span.CopyTo(buffer.AsSpan(total));
                    total += segment.Length;
                }

                reader.AdvanceTo(readBuffer.End);
                if (readResult.IsCompleted)
                {
                    break;
                }
            }

            var rawBody = buffer.AsMemory(0, total);
            var headers = new Dictionary<string, string>(httpContext.Request.Headers.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var h in httpContext.Request.Headers)
            {
                headers[h.Key] = h.Value.ToString();
            }

            var verification = hmacVerifier.Verify(new HmacVerificationRequest(
                SourcePreset.Paddle,
                rawBody,
                secret,
                headers,
                timeProvider.GetUtcNow(),
                paddleOptions.Value.ReplayWindowSeconds));

            if (!verification.IsValid)
            {
                return Results.Unauthorized();
            }

            try
            {
                var result = await processor.ProcessAsync(rawBody, ct);
                return Results.Ok(new
                {
                    outcome = result.Outcome.ToString(),
                    accountId = result.AccountId,
                    planTier = result.PlanTier,
                    monthlyQuota = result.MonthlyQuota
                });
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
