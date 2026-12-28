using Eighty80.Application.Options;
using Microsoft.Extensions.Options;

namespace Eighty80.Infrastructure.DecisionAi;

/// <summary>
/// Atomic UTC-day token kill switch for managed AI providers (clef_flash, jev) in Cloud edition.
/// Tenant BYOK endpoints (openai_compat or custom endpoint/key) and SelfHosted stay unaffected.
/// </summary>
public sealed class DailyAiTokenBudget(
    IOptions<EditionOptions> editionOptions,
    IOptions<CloudAbuseOptions> abuseOptions,
    TimeProvider timeProvider)
{
    private readonly Lock _sync = new();
    private DateOnly _currentDayUtc = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
    private long _usedTokens;

    public static bool IsManagedProvider(string providerKey, bool isByok) =>
        !isByok &&
        (providerKey.Equals(ClefFlashDecisionEngine.Key, StringComparison.OrdinalIgnoreCase) ||
         providerKey.Equals(JevDecisionEngine.Key, StringComparison.OrdinalIgnoreCase));

    public bool HasBudget()
    {
        if (!editionOptions.Value.IsCloud || abuseOptions.Value.MaxDailyAiTokens <= 0)
        {
            return true;
        }

        lock (_sync)
        {
            RollOverIfNeeded();
            return _usedTokens < abuseOptions.Value.MaxDailyAiTokens;
        }
    }

    public void RecordTokens(int? tokensIn)
    {
        if (tokensIn is not > 0)
        {
            return;
        }

        lock (_sync)
        {
            RollOverIfNeeded();
            _usedTokens += tokensIn.Value;
        }
    }

    public long GetUsedToday()
    {
        lock (_sync)
        {
            RollOverIfNeeded();
            return _usedTokens;
        }
    }

    private void RollOverIfNeeded()
    {
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        if (today != _currentDayUtc)
        {
            _currentDayUtc = today;
            _usedTokens = 0;
        }
    }
}
