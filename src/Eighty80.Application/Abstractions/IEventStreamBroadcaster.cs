using Eighty80.Domain.Enums;

namespace Eighty80.Application.Abstractions;

public sealed record EventStreamMessage(
    Guid EventId,
    Guid EndpointId,
    string SourceLabel,
    EventRoute Route,
    float? Score,
    DateTimeOffset ReceivedAtUtc);

public interface IEventStreamBroadcaster
{
    void Publish(EventStreamMessage message);

    IAsyncEnumerable<EventStreamMessage> SubscribeAsync(Guid endpointId, CancellationToken ct);
}
