using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Microsoft.Extensions.Options;

namespace Eighty80.UnitTests;

public sealed class Phase6IsolationUnitTests
{
    [Fact]
    public void EditionOptions_EffectiveAllowHttpDestinations_IsAlwaysFalseInCloud()
    {
        var cloud = new EditionOptions { Mode = EditionMode.Cloud, AllowHttpDestinations = true };
        Assert.False(cloud.EffectiveAllowHttpDestinations);

        var selfDefault = new EditionOptions { Mode = EditionMode.SelfHosted, AllowHttpDestinations = false };
        Assert.False(selfDefault.EffectiveAllowHttpDestinations);

        var selfOptIn = new EditionOptions { Mode = EditionMode.SelfHosted, AllowHttpDestinations = true };
        Assert.True(selfOptIn.EffectiveAllowHttpDestinations);
    }

    [Fact]
    public void DecisionCircuitBreaker_ByokFailures_NeverTripManagedOrOtherTenantBreakers()
    {
        var breaker = new DecisionCircuitBreaker(TimeProvider.System);
        var tenantB = Guid.CreateVersion7();
        var tenantC = Guid.CreateVersion7();

        var managedKey = DecisionCircuitBreaker.GetBreakerKey(ClefFlashDecisionEngine.Key, tenantC, hasByok: false);
        var tenantBKey = DecisionCircuitBreaker.GetBreakerKey(OpenAiCompatDecisionEngine.Key, tenantB, hasByok: true);
        var tenantCKey = DecisionCircuitBreaker.GetBreakerKey(OpenAiCompatDecisionEngine.Key, tenantC, hasByok: true);

        Assert.Equal("clef_flash", managedKey);
        Assert.NotEqual(tenantBKey, tenantCKey);
        Assert.StartsWith("byok:", tenantBKey);

        for (var i = 0; i < DecisionCircuitBreaker.FailureThreshold + 1; i++)
        {
            breaker.RecordFailure(tenantBKey);
        }

        Assert.Equal(CircuitBreakerState.Open, breaker.GetState(tenantBKey));
        Assert.Equal(CircuitBreakerState.Closed, breaker.GetState(managedKey));
        Assert.Equal(CircuitBreakerState.Closed, breaker.GetState(tenantCKey));

        // Endpoint B degraded window drained selectively without touching Endpoint C
        Assert.True(breaker.TryAllowDegradedUnscored(tenantB));
        Assert.True(breaker.TryAllowDegradedUnscored(tenantC));
        var drainedB = breaker.DrainRecoverySummaries(onlyEndpointId: tenantB);
        Assert.Single(drainedB);
        Assert.Equal(tenantB, drainedB[0].EndpointId);
        var drainedRest = breaker.DrainRecoverySummaries();
        Assert.Single(drainedRest);
        Assert.Equal(tenantC, drainedRest[0].EndpointId);
    }

    [Fact]
    public void DecisionEngineResolver_ResolvesAll5ProvidersInSelfHosted_AndBlocksOllamaInCloud()
    {
        var selfOpts = Options.Create(new EditionOptions { Mode = EditionMode.SelfHosted });
        var cloudOpts = Options.Create(new EditionOptions { Mode = EditionMode.Cloud });
        var aiOpts = Options.Create(new DecisionAiOptions());

        IDecisionEngine[] engines =
        [
            new RulesDecisionEngine(),
            new ClefFlashDecisionEngine(new HttpClient(), aiOpts),
            new JevDecisionEngine(new HttpClient(), aiOpts),
            new OpenAiCompatDecisionEngine(new HttpClient(), selfOpts),
            new OllamaDecisionEngine(new HttpClient(), selfOpts, aiOpts)
        ];

        var selfResolver = new DecisionEngineResolver(engines, selfOpts, aiOpts);
        foreach (var key in new[] { "clef_flash", "jev", "openai_compat", "ollama", "rules" })
        {
            Assert.Equal(key, selfResolver.Resolve(key).ProviderKey);
        }

        var cloudResolver = new DecisionEngineResolver(engines, cloudOpts, aiOpts);
        Assert.Throws<InvalidOperationException>(() => cloudResolver.Resolve("ollama"));
    }
}
