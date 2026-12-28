namespace Eighty80.Domain.Entities;

public sealed class Account
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Email { get; set; } = string.Empty;
    public string PlanTier { get; set; } = "free";
    public string? PaddleCustomerId { get; set; }
    public string? PaddleSubId { get; set; }
    public DateTimeOffset? PaddleLastOccurredAt { get; set; }
    public int MonthlyQuota { get; set; } = 500;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<Endpoint> Endpoints { get; set; } = [];
    public ICollection<AccountUsageMonthly> MonthlyUsages { get; set; } = [];
}
