namespace Eighty80.Domain.Entities;

public sealed class AccountUsageMonthly
{
    public Guid AccountId { get; set; }
    public DateOnly MonthStart { get; set; }
    public int EventsIngested { get; set; }

    public Account Account { get; set; } = null!;
}
