using Eighty80.Application.Options;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Eighty80.UnitTests;

public sealed class Phase6hAbuseProtectionTests
{
    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    [Fact]
    public void MagicLink_CooldownSkipsDuplicate_And_DailyCapResetsAtUtcMidnight()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 23, 50, 0, TimeSpan.Zero));
        var dp = DataProtectionProvider.Create("8080-p6h-email-test");
        var opts = Options.Create(new CloudAbuseOptions
        {
            MaxDailyEmails = 2,
            EmailCooldownSeconds = 120
        });

        using var service = new CloudMagicLinkService(dp, opts, clock);

        // First email allowed, duplicate within 120s returns CooldownActive (doesn't consume daily cap)
        Assert.Equal(MagicLinkSendGate.Allowed, service.TryReserveEmailSend("User1@Example.com"));
        Assert.Equal(MagicLinkSendGate.CooldownActive, service.TryReserveEmailSend("user1@example.com"));

        // Second distinct email allowed -> daily cap of 2 now reached
        Assert.Equal(MagicLinkSendGate.Allowed, service.TryReserveEmailSend("user2@example.com"));
        Assert.Equal(MagicLinkSendGate.DailyCapReached, service.TryReserveEmailSend("user3@example.com"));

        // After 121s on same day, cooldown expires for user1 but daily cap is still reached
        clock.Advance(TimeSpan.FromSeconds(121));
        Assert.Equal(MagicLinkSendGate.DailyCapReached, service.TryReserveEmailSend("user1@example.com"));

        // Cross UTC midnight -> daily counter resets cleanly
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(MagicLinkSendGate.Allowed, service.TryReserveEmailSend("user3@example.com"));
    }

    [Fact]
    public void DailyAiTokenBudget_CapsManagedOnly_ResetsAtUtcMidnight_And_UnlimitedInSelfHosted()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 23, 55, 0, TimeSpan.Zero));
        var cloudOpts = Options.Create(new EditionOptions { Mode = EditionMode.Cloud });
        var abuseOpts = Options.Create(new CloudAbuseOptions { MaxDailyAiTokens = 100 });

        var budget = new DailyAiTokenBudget(cloudOpts, abuseOpts, clock);

        Assert.True(DailyAiTokenBudget.IsManagedProvider(ClefFlashDecisionEngine.Key, isByok: false));
        Assert.True(DailyAiTokenBudget.IsManagedProvider(JevDecisionEngine.Key, isByok: false));
        Assert.False(DailyAiTokenBudget.IsManagedProvider(ClefFlashDecisionEngine.Key, isByok: true));
        Assert.False(DailyAiTokenBudget.IsManagedProvider(OpenAiCompatDecisionEngine.Key, isByok: false));
        Assert.False(DailyAiTokenBudget.IsManagedProvider(OpenAiCompatDecisionEngine.Key, isByok: true));

        Assert.True(budget.HasBudget());
        budget.RecordTokens(60);
        Assert.True(budget.HasBudget());
        Assert.Equal(60, budget.GetUsedToday());

        budget.RecordTokens(40);
        Assert.False(budget.HasBudget());

        // UTC midnight rollover restores budget
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.True(budget.HasBudget());
        Assert.Equal(0, budget.GetUsedToday());

        // SelfHosted stays unlimited even when used > MaxDailyAiTokens
        var selfOpts = Options.Create(new EditionOptions { Mode = EditionMode.SelfHosted });
        var selfBudget = new DailyAiTokenBudget(selfOpts, abuseOpts, clock);
        selfBudget.RecordTokens(999_999);
        Assert.True(selfBudget.HasBudget());
    }

    [Fact]
    public void TurnstileValidator_EnforcesDistinctExpectedActions()
    {
        const string okSignin = """{"success":true,"action":"signin","hostname":"8080.sh"}""";
        Assert.True(TurnstileValidator.ValidateSiteVerifyJson(okSignin, "signin", "8080.sh").IsValid);
        Assert.False(TurnstileValidator.ValidateSiteVerifyJson(okSignin, "early_access", "8080.sh").IsValid);
        Assert.False(TurnstileValidator.ValidateSiteVerifyJson(okSignin, "playground_run", "8080.sh").IsValid);
    }
}
