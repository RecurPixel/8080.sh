namespace Eighty80.Infrastructure.Billing;

public sealed class PaddleBillingOptions
{
    public const int FreeMonthlyQuota = 500;
    public const int ProMonthlyQuota = 15_000;
    public const int TeamMonthlyQuota = 100_000;

    public string? WebhookSecret { get; set; }
    public int ReplayWindowSeconds { get; set; } = 300;
    public HashSet<string> ProPriceIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> TeamPriceIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
