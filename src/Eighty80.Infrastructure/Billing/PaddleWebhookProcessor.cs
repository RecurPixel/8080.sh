using System.Data;
using System.Text.Json;
using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Eighty80.Infrastructure.Billing;

public enum PaddleProcessOutcome
{
    Applied,
    Duplicate,
    StaleIgnored,
    AccountNotFound,
    IgnoredEventType
}

public sealed record PaddleProcessResult(
    PaddleProcessOutcome Outcome,
    Guid? AccountId = null,
    string? PlanTier = null,
    int? MonthlyQuota = null);

public sealed class PaddleWebhookProcessor(
    IServiceScopeFactory scopeFactory,
    IOptions<PaddleBillingOptions> options,
    ILogger<PaddleWebhookProcessor> logger)
{
    private static readonly HashSet<string> SupportedEvents = new(StringComparer.OrdinalIgnoreCase)
    {
        "subscription.activated",
        "subscription.updated",
        "subscription.canceled",
        "subscription.past_due",
        "transaction.completed"
    };

    public static bool ShouldApplyUpdate(DateTimeOffset? lastOccurredAt, DateTimeOffset incomingOccurredAt) =>
        !lastOccurredAt.HasValue || incomingOccurredAt > lastOccurredAt.Value;

    public static (string PlanTier, int MonthlyQuota, bool ClearExpiry) ResolvePlan(
        string eventType,
        string? priceId,
        string? status,
        string? customPlanTier,
        PaddleBillingOptions billingOptions)
    {
        if (eventType.Equals("subscription.canceled", StringComparison.OrdinalIgnoreCase))
        {
            return ("free", PaddleBillingOptions.FreeMonthlyQuota, false);
        }

        if (eventType.Equals("subscription.past_due", StringComparison.OrdinalIgnoreCase))
        {
            // Keep existing tier hint if known, do not clear expiry on past_due
            var tier = ResolveTierFromHints(priceId, customPlanTier, billingOptions);
            return (tier, QuotaForTier(tier), false);
        }

        if (!string.IsNullOrWhiteSpace(status) &&
            status.Equals("canceled", StringComparison.OrdinalIgnoreCase))
        {
            return ("free", PaddleBillingOptions.FreeMonthlyQuota, false);
        }

        var resolvedTier = ResolveTierFromHints(priceId, customPlanTier, billingOptions);
        var isPaid = resolvedTier is "pro" or "team";
        return (resolvedTier, QuotaForTier(resolvedTier), isPaid);
    }

    private static string ResolveTierFromHints(string? priceId, string? customPlanTier, PaddleBillingOptions opts)
    {
        if (!string.IsNullOrWhiteSpace(priceId))
        {
            if (opts.TeamPriceIds.Contains(priceId)) return "team";
            if (opts.ProPriceIds.Contains(priceId)) return "pro";
        }

        if (!string.IsNullOrWhiteSpace(customPlanTier))
        {
            var normalized = customPlanTier.Trim().ToLowerInvariant();
            if (normalized is "team" or "pro" or "free")
            {
                return normalized;
            }
        }

        // Default paid subscription/transaction hint when no explicit price mapping is supplied
        return "pro";
    }

    public static int QuotaForTier(string planTier) => planTier switch
    {
        "team" => PaddleBillingOptions.TeamMonthlyQuota,
        "pro" => PaddleBillingOptions.ProMonthlyQuota,
        _ => PaddleBillingOptions.FreeMonthlyQuota
    };

    public async Task<PaddleProcessResult> ProcessAsync(ReadOnlyMemory<byte> rawBodyUtf8, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(rawBodyUtf8);
        var root = doc.RootElement;

        var eventId = GetString(root, "event_id");
        var eventType = GetString(root, "event_type");
        var occurredAtRaw = GetString(root, "occurred_at");

        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(eventType) ||
            !DateTimeOffset.TryParse(occurredAtRaw, out var occurredAtParsed))
        {
            throw new JsonException("Paddle webhook missing event_id, event_type, or valid occurred_at.");
        }

        var occurredAtUtc = occurredAtParsed.ToUniversalTime();
        var data = root.TryGetProperty("data", out var dObj) && dObj.ValueKind == JsonValueKind.Object
            ? dObj
            : default;

        var customerId = data.ValueKind == JsonValueKind.Object ? GetString(data, "customer_id") : null;
        var subId = eventType.StartsWith("subscription.", StringComparison.OrdinalIgnoreCase) && data.ValueKind == JsonValueKind.Object
            ? GetString(data, "id")
            : data.ValueKind == JsonValueKind.Object ? GetString(data, "subscription_id") : null;
        var status = data.ValueKind == JsonValueKind.Object ? GetString(data, "status") : null;
        var priceId = ExtractFirstPriceId(data);
        var (customAccountId, customEmail, customPlanTier) = ExtractCustomData(data);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose)
        {
            await conn.OpenAsync(ct);
        }

        try
        {
            await using var tx = await conn.BeginTransactionAsync(ct);

            // 1. Atomic event deduplication
            await using (var dedupeCmd = new NpgsqlCommand(
                """
                INSERT INTO paddle_webhook_events (event_id, event_type, occurred_at, processed_at)
                VALUES (@eventId, @eventType, @occurredAt, now())
                ON CONFLICT (event_id) DO NOTHING;
                """,
                conn,
                tx))
            {
                dedupeCmd.Parameters.AddWithValue("eventId", eventId);
                dedupeCmd.Parameters.AddWithValue("eventType", eventType);
                dedupeCmd.Parameters.AddWithValue("occurredAt", occurredAtUtc);

                var inserted = await dedupeCmd.ExecuteNonQueryAsync(ct);
                if (inserted == 0)
                {
                    await tx.CommitAsync(ct);
                    return new PaddleProcessResult(PaddleProcessOutcome.Duplicate);
                }
            }

            if (!SupportedEvents.Contains(eventType))
            {
                await tx.CommitAsync(ct);
                return new PaddleProcessResult(PaddleProcessOutcome.IgnoredEventType);
            }

            // 2. Resolve target account
            var accountId = await FindAccountIdAsync(conn, tx, customAccountId, customerId, customEmail, ct);
            if (!accountId.HasValue)
            {
                await tx.CommitAsync(ct);
                logger.LogWarning("Paddle event {EventId} ({EventType}) could not match an account.", eventId, eventType);
                return new PaddleProcessResult(PaddleProcessOutcome.AccountNotFound);
            }

            // 3. Out-of-order guarded account update
            var (planTier, monthlyQuota, clearExpiry) = ResolvePlan(eventType, priceId, status, customPlanTier, options.Value);
            await using (var updateCmd = new NpgsqlCommand(
                """
                UPDATE accounts
                SET plan_tier = @planTier,
                    monthly_quota = @monthlyQuota,
                    paddle_customer_id = COALESCE(@customerId, paddle_customer_id),
                    paddle_sub_id = COALESCE(@subId, paddle_sub_id),
                    paddle_last_occurred_at = @occurredAt
                WHERE id = @accountId
                  AND @occurredAt > COALESCE(paddle_last_occurred_at, '-infinity'::timestamptz);
                """,
                conn,
                tx))
            {
                updateCmd.Parameters.AddWithValue("planTier", planTier);
                updateCmd.Parameters.AddWithValue("monthlyQuota", monthlyQuota);
                updateCmd.Parameters.AddWithValue("customerId", (object?)customerId ?? DBNull.Value);
                updateCmd.Parameters.AddWithValue("subId", (object?)subId ?? DBNull.Value);
                updateCmd.Parameters.AddWithValue("occurredAt", occurredAtUtc);
                updateCmd.Parameters.AddWithValue("accountId", accountId.Value);

                var updated = await updateCmd.ExecuteNonQueryAsync(ct);
                if (updated == 0)
                {
                    await tx.CommitAsync(ct);
                    return new PaddleProcessResult(PaddleProcessOutcome.StaleIgnored, accountId.Value);
                }
            }

            // 4. Clear expires_at on linked endpoints when active/paid
            if (clearExpiry)
            {
                await using var clearCmd = new NpgsqlCommand(
                    "UPDATE endpoints SET expires_at = NULL WHERE account_id = @accountId AND expires_at IS NOT NULL;",
                    conn,
                    tx);
                clearCmd.Parameters.AddWithValue("accountId", accountId.Value);
                await clearCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return new PaddleProcessResult(PaddleProcessOutcome.Applied, accountId.Value, planTier, monthlyQuota);
        }
        finally
        {
            if (shouldClose)
            {
                await conn.CloseAsync();
            }
        }
    }

    private static async Task<Guid?> FindAccountIdAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid? customAccountId,
        string? customerId,
        string? email,
        CancellationToken ct)
    {
        if (customAccountId.HasValue)
        {
            await using var cmd = new NpgsqlCommand("SELECT id FROM accounts WHERE id = @id;", conn, tx);
            cmd.Parameters.AddWithValue("id", customAccountId.Value);
            var res = await cmd.ExecuteScalarAsync(ct);
            if (res is Guid g) return g;
        }

        if (!string.IsNullOrWhiteSpace(customerId))
        {
            await using var cmd = new NpgsqlCommand("SELECT id FROM accounts WHERE paddle_customer_id = @cid LIMIT 1;", conn, tx);
            cmd.Parameters.AddWithValue("cid", customerId);
            var res = await cmd.ExecuteScalarAsync(ct);
            if (res is Guid g) return g;
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            await using var cmd = new NpgsqlCommand("SELECT id FROM accounts WHERE lower(email) = lower(@email) LIMIT 1;", conn, tx);
            cmd.Parameters.AddWithValue("email", email.Trim());
            var res = await cmd.ExecuteScalarAsync(ct);
            if (res is Guid g) return g;
        }

        return null;
    }

    private static string? ExtractFirstPriceId(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() == 0)
        {
            return null;
        }

        var first = items[0];
        if (first.ValueKind == JsonValueKind.Object &&
            first.TryGetProperty("price", out var price) &&
            price.ValueKind == JsonValueKind.Object)
        {
            return GetString(price, "id");
        }

        return null;
    }

    private static (Guid? AccountId, string? Email, string? PlanTier) ExtractCustomData(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("custom_data", out var custom) ||
            custom.ValueKind != JsonValueKind.Object)
        {
            return (null, null, null);
        }

        var rawId = GetString(custom, "account_id");
        Guid? accountId = Guid.TryParse(rawId, out var parsed) ? parsed : null;
        var email = GetString(custom, "email");
        var planTier = GetString(custom, "plan_tier");
        return (accountId, email, planTier);
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
