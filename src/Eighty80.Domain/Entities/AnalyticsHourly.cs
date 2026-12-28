namespace Eighty80.Domain.Entities;

public sealed class AnalyticsHourly
{
    public Guid EndpointId { get; set; }
    public DateTimeOffset BucketHour { get; set; }
    public int TotalIn { get; set; }
    public int ForwardedCnt { get; set; }
    public int ReviewCnt { get; set; }
    public int QuarantinedCnt { get; set; }
    public int UnscoredCnt { get; set; }
    public int FailedDeliveries { get; set; }
    public int FeedbackFp { get; set; }
    public int FeedbackFn { get; set; }
    public int[] ScoreBuckets { get; set; } = new int[10];
    public long DecisionMsSum { get; set; }
    public int ScoredCnt { get; set; }

    public Endpoint Endpoint { get; set; } = null!;
}
