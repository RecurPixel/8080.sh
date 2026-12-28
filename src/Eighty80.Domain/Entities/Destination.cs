using Eighty80.Domain.Enums;

namespace Eighty80.Domain.Entities;

public sealed class Destination
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid EndpointId { get; set; }
    public DestinationChannel Channel { get; set; }
    public byte[] ConfigJsonEnc { get; set; } = [];
    public bool Enabled { get; set; } = true;
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? DisabledAt { get; set; }
    public string? DisabledReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Endpoint Endpoint { get; set; } = null!;
}
