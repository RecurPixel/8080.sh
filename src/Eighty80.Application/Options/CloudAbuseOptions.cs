namespace Eighty80.Application.Options;

/// <summary>
/// Abuse protection, registration batch limits, and spend caps applied in Cloud edition only.
/// SelfHosted remains unlimited. Setting a cap to 0 disables that cap.
/// </summary>
public sealed class CloudAbuseOptions
{
    public int MaxDailyEmails { get; set; } = 80;
    public int EmailCooldownSeconds { get; set; } = 120;
    public int MaxNewAccountsPerDay { get; set; }
    public int MaxTotalAccounts { get; set; }
    public int AnonEndpointHourlyLimit { get; set; } = 3;
    public int AnonEventCap { get; set; } = 50;
    public long MaxDailyAiTokens { get; set; } = 5_000_000L;
    public string NewAccountPlan { get; set; } = "free";
    public int NewAccountQuota { get; set; } = 500;
}
