using Eighty80.Domain.Enums;

namespace Eighty80.Application.Abstractions;

public interface IAnalyticsCollector
{
    void Record(AnalyticsSample sample);

    void RecordDeliveryFailure(Guid endpointId, DateTimeOffset occurredAtUtc);

    Task FlushAsync(CancellationToken ct = default);
}

public sealed record AnalyticsSample(
    Guid EndpointId,
    DateTimeOffset ReceivedAtUtc,
    EventRoute Route,
    float? Score,
    int? DecisionMs,
    bool DeliveryFailed = false,
    bool FeedbackFalsePositive = false,
    bool FeedbackFalseNegative = false,
    bool IncrementTotalIn = true);
