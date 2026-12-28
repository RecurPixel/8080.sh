using Eighty80.Domain.Enums;

namespace Eighty80.Application.Abstractions;

public interface IAnalyticsCollector
{
    void Record(AnalyticsSample sample);
}

public sealed record AnalyticsSample(
    Guid EndpointId,
    DateTimeOffset ReceivedAtUtc,
    EventRoute Route,
    float? Score,
    int? DecisionMs,
    bool DeliveryFailed = false,
    bool FeedbackFalsePositive = false,
    bool FeedbackFalseNegative = false);
