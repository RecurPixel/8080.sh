namespace Eighty80.Infrastructure.Outbox;

public sealed class OutboxWorkerOptions
{
    public int BatchSize { get; set; } = 10;
    public int PollIntervalMs { get; set; } = 250;
    public int LockDurationSeconds { get; set; } = 60;
    public int[] BackoffScheduleSeconds { get; set; } = [5, 20, 60, 300];
    public int BurstDrainIntervalSeconds { get; set; } = 60;
    public int AnalyticsFlushIntervalSeconds { get; set; } = 2;
    public int TerminalFailureDisableThreshold { get; set; } = 5;
}
