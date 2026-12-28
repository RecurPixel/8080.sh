using Eighty80.Domain.Enums;

namespace Eighty80.Domain.Entities;

public sealed class OutboxJob
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeliveryId { get; set; } = Guid.CreateVersion7();
    public OutboxJobType JobType { get; set; }
    public Guid? EndpointId { get; set; }
    public Guid? EventId { get; set; }
    public Guid? DestinationId { get; set; }
    public OutboxStatus Status { get; set; } = OutboxStatus.Queued;
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; } = 5;
    public DateTimeOffset NextRunAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LockedUntil { get; set; }
    public string? LastError { get; set; }
    public int? LastHttpCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
