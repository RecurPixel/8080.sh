namespace Eighty80.Application.Abstractions;

public interface IDecisionEngine
{
    string ProviderKey { get; }

    Task<DecisionResult> ScoreAsync(
        DecisionRequest request,
        ProviderCredentials? byok,
        CancellationToken ct = default);
}

public sealed record DecisionRequest(string RuleText, string CleanedJson, string SourcePreset);

public sealed record DecisionResult(
    float? Score,
    string ModelId,
    int LatencyMs,
    int TokensIn,
    bool Degraded,
    string? Error);

public sealed record ProviderCredentials(string? EndpointUrl, string? ModelId, string? ApiKey);
