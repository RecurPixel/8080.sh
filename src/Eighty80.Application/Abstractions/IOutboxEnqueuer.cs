namespace Eighty80.Application.Abstractions;

public interface IOutboxEnqueuer
{
    Task<Guid> EnqueueScoreEventAsync(
        Guid endpointId,
        Guid eventId,
        CancellationToken ct = default);

    Task<Guid> EnqueueDeliveryAsync(
        Guid endpointId,
        Guid eventId,
        Guid destinationId,
        CancellationToken ct = default);

    Task<Guid> EnqueueBurstDigestAsync(
        Guid endpointId,
        Guid? destinationId = null,
        CancellationToken ct = default);
}
