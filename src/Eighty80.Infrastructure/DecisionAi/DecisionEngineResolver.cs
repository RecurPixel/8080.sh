using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Microsoft.Extensions.Options;

namespace Eighty80.Infrastructure.DecisionAi;

public sealed class DecisionEngineResolver : IDecisionEngineResolver
{
    private readonly Dictionary<string, IDecisionEngine> _engines;
    private readonly EditionOptions _editionOptions;
    private readonly DecisionAiOptions _decisionOptions;

    public DecisionEngineResolver(
        IEnumerable<IDecisionEngine> engines,
        IOptions<EditionOptions> editionOptions,
        IOptions<DecisionAiOptions> decisionOptions)
    {
        _engines = engines.ToDictionary(e => e.ProviderKey, StringComparer.OrdinalIgnoreCase);
        _editionOptions = editionOptions.Value;
        _decisionOptions = decisionOptions.Value;
    }

    public IDecisionEngine Resolve(string providerKey)
    {
        var key = string.IsNullOrWhiteSpace(providerKey) ||
                  providerKey.Equals("default", StringComparison.OrdinalIgnoreCase)
            ? GetDefaultProviderKey()
            : providerKey.Trim().ToLowerInvariant();

        if (_editionOptions.IsCloud && key == OllamaDecisionEngine.Key)
        {
            throw new InvalidOperationException("Ollama decision engine is disabled in Cloud edition.");
        }

        if (_engines.TryGetValue(key, out var engine))
        {
            return engine;
        }

        throw new InvalidOperationException($"Unknown decision engine provider '{providerKey}'.");
    }

    private string GetDefaultProviderKey()
    {
        if (_editionOptions.IsCloud)
        {
            return ClefFlashDecisionEngine.Key;
        }

        return string.IsNullOrWhiteSpace(_decisionOptions.DefaultProvider)
            ? RulesDecisionEngine.Key
            : _decisionOptions.DefaultProvider.Trim().ToLowerInvariant();
    }
}
