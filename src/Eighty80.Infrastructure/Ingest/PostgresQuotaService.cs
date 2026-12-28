using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Eighty80.Infrastructure.Ingest;

public sealed class PostgresQuotaService(
    IServiceScopeFactory scopeFactory,
    IOptions<EditionOptions> editionOptions) : IQuotaService
{
    public async Task<QuotaCheckResult> TryConsumeAsync(
        Guid accountId,
        int monthlyQuota,
        DateOnly utcMonthStart,
        CancellationToken ct = default)
    {
        if (editionOptions.Value.IsSelfHosted)
        {
            return new QuotaCheckResult(Allowed: true, CurrentUsage: 0, MonthlyQuota: int.MaxValue);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        var shouldClose = conn.State != System.Data.ConnectionState.Open;
        if (shouldClose)
        {
            await conn.OpenAsync(ct);
        }

        try
        {
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO account_usage_monthly (account_id, month_start, events_ingested)
                SELECT @accountId, @monthStart, 1
                WHERE @monthlyQuota > 0
                ON CONFLICT (account_id, month_start)
                DO UPDATE SET events_ingested = account_usage_monthly.events_ingested + 1
                WHERE account_usage_monthly.events_ingested < @monthlyQuota
                RETURNING events_ingested;
                """,
                conn);

            cmd.Parameters.AddWithValue("accountId", accountId);
            cmd.Parameters.AddWithValue("monthStart", utcMonthStart);
            cmd.Parameters.AddWithValue("monthlyQuota", monthlyQuota);

            var result = await cmd.ExecuteScalarAsync(ct);
            if (result is int newCount)
            {
                return new QuotaCheckResult(Allowed: true, CurrentUsage: newCount, MonthlyQuota: monthlyQuota);
            }

            return new QuotaCheckResult(Allowed: false, CurrentUsage: monthlyQuota, MonthlyQuota: monthlyQuota);
        }
        finally
        {
            if (shouldClose)
            {
                await conn.CloseAsync();
            }
        }
    }
}
