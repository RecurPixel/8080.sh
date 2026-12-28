namespace Eighty80.Domain.Entities;

public sealed class EndpointRule
{
    public Guid EndpointId { get; set; }
    public int Version { get; set; }
    public string RuleText { get; set; } = string.Empty;
    public string RuleMode { get; set; } = "ai_bool";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Endpoint Endpoint { get; set; } = null!;
}
