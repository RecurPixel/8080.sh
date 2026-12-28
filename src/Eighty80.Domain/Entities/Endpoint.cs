using Eighty80.Domain.Enums;

namespace Eighty80.Domain.Entities;

public sealed class Endpoint
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid? AccountId { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string IngestTokenHash { get; set; } = string.Empty;
    public string ManageTokenHash { get; set; } = string.Empty;
    public string FeedTokenHash { get; set; } = string.Empty;
    public byte[]? HmacSecretEnc { get; set; }
    public EndpointStatus Status { get; set; } = EndpointStatus.Active;
    public SourcePreset SourcePreset { get; set; } = SourcePreset.Generic;
    public string AllowlistPaths { get; set; } = "[]";
    public float Threshold { get; set; } = 0.80f;
    public float ReviewFloor { get; set; } = 0.45f;
    public int MaxAlertsPerMin { get; set; } = 10;
    public string AiProvider { get; set; } = "default";
    public string? AiModel { get; set; }
    public string? AiEndpointUrl { get; set; }
    public byte[]? AiApiKeyEnc { get; set; }
    public int ActiveRuleVersion { get; set; } = 1;
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Account? Account { get; set; }
    public ICollection<EndpointRule> Rules { get; set; } = [];
    public ICollection<Destination> Destinations { get; set; } = [];
    public ICollection<WebhookEvent> Events { get; set; } = [];
}
