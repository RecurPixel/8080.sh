using System.Globalization;
using System.Text.RegularExpressions;
using Eighty80.Application.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Eighty80.Infrastructure.Persistence;

public sealed partial class DailyPartitionManager(
    IServiceScopeFactory scopeFactory,
    IOptions<EditionOptions> editionOptions,
    ILogger<DailyPartitionManager> logger,
    TimeProvider timeProvider)
{
    public const int DefaultDaysAhead = 3;

    [GeneratedRegex(@"^event_payloads_(\d{4})_(\d{2})_(\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex PartitionNameRegex();

    public async Task MaintainPartitionsAsync(DateOnly? utcToday = null, CancellationToken ct = default)
    {
        var today = utcToday ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        await EnsurePartitionsAsync(today, DefaultDaysAhead, ct);
        await DropExpiredPartitionsAsync(today, editionOptions.Value.PayloadRetentionDays, ct);
    }

    public async Task<IReadOnlyList<string>> EnsurePartitionsAsync(
        DateOnly? utcToday = null,
        int daysAhead = DefaultDaysAhead,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(daysAhead);

        var today = utcToday ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var created = new List<string>(daysAhead + 1);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        for (var offset = 0; offset <= daysAhead; offset++)
        {
            var day = today.AddDays(offset);
            var nextDay = day.AddDays(1);
            var partitionName = FormatPartitionName(day);
            var fromIso = FormatUtcMidnight(day);
            var toIso = FormatUtcMidnight(nextDay);

            // Partition identifiers and bounds are strictly formatted from validated DateOnly values.
            var sql =
                $"CREATE TABLE IF NOT EXISTS {partitionName} " +
                $"PARTITION OF event_payloads FOR VALUES FROM ('{fromIso}') TO ('{toIso}');";

            await db.Database.ExecuteSqlRawAsync(sql, ct);
            created.Add(partitionName);
        }

        logger.LogInformation(
            "Ensured {Count} daily event_payloads partitions ({Start}..{End}).",
            created.Count,
            created[0],
            created[^1]);

        return created;
    }

    public async Task<IReadOnlyList<string>> DropExpiredPartitionsAsync(
        DateOnly? utcToday = null,
        int? retentionDays = null,
        CancellationToken ct = default)
    {
        var effectiveRetention = retentionDays ?? editionOptions.Value.PayloadRetentionDays;
        ArgumentOutOfRangeException.ThrowIfLessThan(effectiveRetention, 1);

        var today = utcToday ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var cutoff = today.AddDays(-effectiveRetention);
        var dropped = new List<string>();

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var existingPartitions = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT child.relname AS "Value"
                FROM pg_inherits inh
                JOIN pg_class parent ON parent.oid = inh.inhparent
                JOIN pg_class child ON child.oid = inh.inhrelid
                JOIN pg_namespace ns ON ns.oid = parent.relnamespace
                WHERE parent.relname = 'event_payloads'
                  AND ns.nspname = current_schema()
                ORDER BY child.relname
                """)
            .ToListAsync(ct);

        foreach (var name in existingPartitions)
        {
            if (!TryParsePartitionDate(name, out var partitionDate))
            {
                continue;
            }

            if (partitionDate < cutoff)
            {
                var safeName = FormatPartitionName(partitionDate);
                var dropSql = $"DROP TABLE IF EXISTS {safeName};";
                await db.Database.ExecuteSqlRawAsync(dropSql, ct);
                dropped.Add(safeName);
            }
        }

        if (dropped.Count > 0)
        {
            logger.LogInformation(
                "Dropped {Count} expired event_payloads partitions older than {Cutoff}: {Partitions}",
                dropped.Count,
                cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                string.Join(", ", dropped));
        }

        return dropped;
    }

    public async Task<bool> IsPartitionedTablePresentAsync(CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var exists = await db.Database
            .SqlQueryRaw<bool>(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_class c
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE c.relname = 'event_payloads'
                      AND c.relkind = 'p'
                      AND n.nspname = current_schema()
                ) AS "Value"
                """)
            .SingleAsync(ct);

        return exists;
    }

    public static string FormatPartitionName(DateOnly day) =>
        $"event_payloads_{day.Year:D4}_{day.Month:D2}_{day.Day:D2}";

    private static string FormatUtcMidnight(DateOnly day) =>
        $"{day.Year:D4}-{day.Month:D2}-{day.Day:D2}T00:00:00Z";

    private static bool TryParsePartitionDate(string name, out DateOnly date)
    {
        date = default;
        var match = PartitionNameRegex().Match(name);
        if (!match.Success)
        {
            return false;
        }

        var year = int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
        var month = int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
        var day = int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture);

        try
        {
            date = new DateOnly(year, month, day);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}
