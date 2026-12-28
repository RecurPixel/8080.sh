namespace Eighty80.Application.Abstractions;

public interface IQuotaService
{
    Task<QuotaCheckResult> TryConsumeAsync(
        Guid accountId,
        int monthlyQuota,
        DateOnly utcMonthStart,
        CancellationToken ct = default);
}

public sealed record QuotaCheckResult(bool Allowed, int CurrentUsage, int MonthlyQuota);
