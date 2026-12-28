namespace Eighty80.Domain.Entities;

public sealed class EventPayload
{
    public Guid EventId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public string CleanedPayload { get; set; } = "{}";
}
