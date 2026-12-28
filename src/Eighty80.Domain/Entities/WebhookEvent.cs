using Eighty80.Domain.Enums;

namespace Eighty80.Domain.Entities;

public sealed class WebhookEvent
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid EndpointId { get; set; }
    public string? IdempotencyKey { get; set; }
    public string SourceLabel { get; set; } = string.Empty;
    public bool PayloadTruncated { get; set; }
    public int RuleVersion { get; set; }
    public string? AiProviderUsed { get; set; }
    public float? Score { get; set; }
    public EventRoute Route { get; set; } = EventRoute.Pending;
    public int? DecisionMs { get; set; }
    public int? TokensIn { get; set; }
    public string? Feedback { get; set; }
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Endpoint Endpoint { get; set; } = null!;
}
