using Eighty80.Application.Options;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Billing;
using Eighty80.Web.Security;

namespace Eighty80.UnitTests;

public sealed class Phase4BillingAuthGdprTests
{
    [Fact]
    public void Paddle_ShouldApplyUpdate_GuardsOutOfOrderEvents()
    {
        var t1 = new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);

        Assert.True(PaddleWebhookProcessor.ShouldApplyUpdate(null, t1));
        Assert.True(PaddleWebhookProcessor.ShouldApplyUpdate(t1, t2));
        Assert.False(PaddleWebhookProcessor.ShouldApplyUpdate(t2, t1));
        Assert.False(PaddleWebhookProcessor.ShouldApplyUpdate(t1, t1));
    }

    [Fact]
    public void Paddle_ResolvePlan_MapsTiersAndQuotas()
    {
        var opts = new PaddleBillingOptions
        {
            ProPriceIds = ["pri_pro"],
            TeamPriceIds = ["pri_team"]
        };

        var pro = PaddleWebhookProcessor.ResolvePlan("subscription.activated", "pri_pro", "active", null, opts);
        Assert.Equal(("pro", 15_000, true), pro);

        var team = PaddleWebhookProcessor.ResolvePlan("transaction.completed", "pri_team", "completed", null, opts);
        Assert.Equal(("team", 100_000, true), team);

        var canceled = PaddleWebhookProcessor.ResolvePlan("subscription.canceled", "pri_team", "canceled", null, opts);
        Assert.Equal(("free", 500, false), canceled);

        var pastDue = PaddleWebhookProcessor.ResolvePlan("subscription.past_due", "pri_pro", "past_due", null, opts);
        Assert.Equal(("pro", 15_000, false), pastDue);
    }

    [Fact]
    public void LocalAdminAuthService_VerifiesHashedAndPlaintextPasswords()
    {
        var helper = new LocalAdminAuthService("admin@8080.local", null, "SuperStrong!123");
        Assert.True(helper.UsedPlaintextPassword);
        Assert.True(helper.VerifyCredentials("admin@8080.local", "SuperStrong!123"));
        Assert.True(helper.VerifyCredentials("ADMIN@8080.LOCAL", "SuperStrong!123"));
        Assert.False(helper.VerifyCredentials("admin@8080.local", "wrong"));
        Assert.False(helper.VerifyCredentials("other@8080.local", "SuperStrong!123"));

        var hash = helper.HashPasswordForEmail("ops@8080.local", "HashOnly#456");
        var hashedSvc = new LocalAdminAuthService("ops@8080.local", hash, null);
        Assert.False(hashedSvc.UsedPlaintextPassword);
        Assert.True(hashedSvc.VerifyCredentials("ops@8080.local", "HashOnly#456"));
        Assert.False(hashedSvc.VerifyCredentials("ops@8080.local", "wrong"));
    }

    [Fact]
    public void EditionOptions_FeatureFlagsAndMetadataRetentionValidation()
    {
        var cloud = new EditionOptions { Mode = EditionMode.Cloud, EventMetadataRetentionDays = 30 };
        cloud.Validate();
        Assert.True(cloud.BillingEnabled);
        Assert.True(cloud.QuotasEnforced);
        Assert.False(cloud.LocalAdminAuthEnabled);
        Assert.False(cloud.OllamaEnabled);

        var self = new EditionOptions { Mode = EditionMode.SelfHosted, EventMetadataRetentionDays = 90 };
        self.Validate();
        Assert.False(self.BillingEnabled);
        Assert.False(self.QuotasEnforced);
        Assert.True(self.LocalAdminAuthEnabled);
        Assert.True(self.OllamaEnabled);

        var invalid = new EditionOptions { EventMetadataRetentionDays = 0 };
        Assert.Throws<InvalidOperationException>(() => invalid.Validate());
    }
}
