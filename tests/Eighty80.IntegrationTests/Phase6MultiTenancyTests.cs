using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Infrastructure.Outbox;
using Eighty80.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RecurPixel.Notify;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class Phase6MultiTenancyTests(PostgresFixture fixture)
{
    private static string Sha256HexLower(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    [Fact]
    public async Task CrossTenant_Isolation_BlocksCookie_ManageToken_AndFeedAccess()
    {
        using var clientA = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });
        using var clientB = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        var respA = await clientA.PostAsJsonAsync("/api/v1/endpoints", new { slug = "tenant-a", preset = "stripe", ruleText = "Did a payment fail?" });
        var respB = await clientB.PostAsJsonAsync("/api/v1/endpoints", new { slug = "tenant-b", preset = "stripe", ruleText = "Did a payment fail?" });
        var a = await respA.Content.ReadFromJsonAsync<JsonElement>();
        var b = await respB.Content.ReadFromJsonAsync<JsonElement>();

        var idA = a.GetProperty("id").GetGuid();
        var mngA = a.GetProperty("manageToken").GetString()!;
        var feedA = a.GetProperty("feedToken").GetString()!;
        var idB = b.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await clientA.PostAsJsonAsync($"/e/{idA}/session", new { token = mngA })).StatusCode);

        // Endpoint A's cookie cannot access ANY of Endpoint B's routes
        Assert.Equal(HttpStatusCode.Unauthorized, (await clientA.GetAsync($"/e/{idB}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await clientA.GetAsync($"/e/{idB}/events")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await clientA.GetAsync($"/e/{idB}/events/export?format=json")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await clientA.GetAsync($"/e/{idB}/stream")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await clientA.GetAsync($"/e/{idB}/settings")).StatusCode);

        // Endpoint A's manage token cannot delete Endpoint B
        var delReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/endpoints/{idB}");
        delReq.Headers.Add("X-Manage-Token", mngA);
        Assert.Equal(HttpStatusCode.Unauthorized, (await clientA.SendAsync(delReq)).StatusCode);

        // Seed an event on B and verify A's JSON Feed never contains it
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Events.Add(new WebhookEvent
            {
                EndpointId = idB,
                SourceLabel = "tenant-b-secret-event",
                RuleVersion = 1,
                Route = EventRoute.Forwarded,
                Score = 0.95f,
                ReceivedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var feedJsonA = await clientA.GetStringAsync($"/feed/{feedA}.json?route=all");
        Assert.DoesNotContain("tenant-b-secret-event", feedJsonA);
    }

    [Fact]
    public async Task Quota_Isolation_AccountAHittingLimitDoesNotHoldAccountB()
    {
        var now = DateTimeOffset.UtcNow;
        var monthStart = new DateOnly(now.Year, now.Month, 1);
        var ingA = $"ing_qa_{Guid.NewGuid():N}";
        var ingB = $"ing_qb_{Guid.NewGuid():N}";
        Guid accAId, epAId, epBId;

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var accA = new Account { Email = $"qa-{Guid.NewGuid():N}"[..18] + "@example.com", MonthlyQuota = 2, CreatedAt = now };
            var accB = new Account { Email = $"qb-{Guid.NewGuid():N}"[..18] + "@example.com", MonthlyQuota = 10, CreatedAt = now };
            accAId = accA.Id;

            var epA = new Endpoint { AccountId = accA.Id, Slug = "quota-a", IngestTokenHash = Sha256HexLower(ingA), ManageTokenHash = Sha256HexLower($"m_{Guid.NewGuid():N}"), FeedTokenHash = Sha256HexLower($"f_{Guid.NewGuid():N}"), AiProvider = "rules", SourcePreset = SourcePreset.Generic, ActiveRuleVersion = 1, CreatedAt = now };
            var epB = new Endpoint { AccountId = accB.Id, Slug = "quota-b", IngestTokenHash = Sha256HexLower(ingB), ManageTokenHash = Sha256HexLower($"m_{Guid.NewGuid():N}"), FeedTokenHash = Sha256HexLower($"f_{Guid.NewGuid():N}"), AiProvider = "rules", SourcePreset = SourcePreset.Generic, ActiveRuleVersion = 1, CreatedAt = now };
            epAId = epA.Id;
            epBId = epB.Id;

            db.Accounts.AddRange(accA, accB);
            db.Endpoints.AddRange(epA, epB);
            db.EndpointRules.AddRange(
                new EndpointRule { EndpointId = epAId, Version = 1, RuleText = "type == alert", RuleMode = "deterministic_path", CreatedAt = now },
                new EndpointRule { EndpointId = epBId, Version = 1, RuleText = "type == alert", RuleMode = "deterministic_path", CreatedAt = now });
            await db.SaveChangesAsync();
        }

        using var client = fixture.Factory.CreateClient();
        for (var i = 0; i < 3; i++)
        {
            var r = await client.PostAsync($"/in/{ingA}", new StringContent($$"""{"type":"alert","n":{{i}}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        }

        for (var i = 0; i < 2; i++)
        {
            var r = await client.PostAsync($"/in/{ingB}", new StringContent($$"""{"type":"alert","n":{{i}}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        }

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var usageA = await db.AccountUsageMonthly.AsNoTracking().SingleAsync(u => u.AccountId == accAId && u.MonthStart == monthStart);
            Assert.Equal(2, usageA.EventsIngested);

            Assert.Equal(1, await db.Events.AsNoTracking().CountAsync(e => e.EndpointId == epAId && e.Route == EventRoute.Held));
            Assert.Equal(0, await db.Events.AsNoTracking().CountAsync(e => e.EndpointId == epBId && e.Route == EventRoute.Held));
            Assert.Equal(2, await db.OutboxJobs.AsNoTracking().CountAsync(j => j.EndpointId == epBId && j.JobType == OutboxJobType.ScoreEvent));
        }
    }

    [Fact]
    public async Task Byok_Breaker_Ssrf_And_Burst_Isolation()
    {
        var breaker = fixture.Factory.Services.GetRequiredService<DecisionCircuitBreaker>();
        var burst = fixture.Factory.Services.GetRequiredService<BurstFloodSummarizer>();
        var protector = fixture.Factory.Services.GetRequiredService<ISecretProtector>();

        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var respA = await client.PostAsJsonAsync("/api/v1/endpoints", new { slug = "iso-a", preset = "stripe", ruleText = "Did a payment fail?" });
        var respB = await client.PostAsJsonAsync("/api/v1/endpoints", new { slug = "iso-b", preset = "stripe", ruleText = "Did a payment fail?" });
        var a = await respA.Content.ReadFromJsonAsync<JsonElement>();
        var b = await respB.Content.ReadFromJsonAsync<JsonElement>();
        var epAId = a.GetProperty("id").GetGuid();
        var mngA = a.GetProperty("manageToken").GetString()!;
        var epBId = b.GetProperty("id").GetGuid();

        const string secretB = "sk-tenant-b-private-byok-key-99999";
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var epB = await db.Endpoints.SingleAsync(e => e.Id == epBId);
            epB.AiProvider = OpenAiCompatDecisionEngine.Key;
            epB.AiEndpointUrl = "https://openrouter.ai/api/v1";
            epB.AiApiKeyEnc = protector.ProtectString(secretB, "endpoints", epBId, "ai_api_key_enc");
            await db.SaveChangesAsync();
        }

        // Endpoint B failing BYOK breaker never trips managed clef_flash breaker
        var byokKeyB = DecisionCircuitBreaker.GetBreakerKey(OpenAiCompatDecisionEngine.Key, epBId, hasByok: true);
        var managedKey = DecisionCircuitBreaker.GetBreakerKey(ClefFlashDecisionEngine.Key, epAId, hasByok: false);
        for (var i = 0; i < DecisionCircuitBreaker.FailureThreshold + 1; i++)
        {
            breaker.RecordFailure(byokKeyB);
        }

        Assert.Equal(CircuitBreakerState.Open, breaker.GetState(byokKeyB));
        Assert.Equal(CircuitBreakerState.Closed, breaker.GetState(managedKey));

        // Endpoint B's secret never leaks into Endpoint A's HTML
        await client.PostAsJsonAsync($"/e/{epAId}/session", new { token = mngA });
        var htmlA = await client.GetStringAsync($"/e/{epAId}/settings");
        Assert.DoesNotContain(secretB, htmlA);

        // Cloud SSRF guard blocks localhost & IMDS on BYOK OpenAI-compat URLs
        var ssrfServices = new ServiceCollection();
        ssrfServices.AddHttpClient("ssrf-test").ConfigureRecurPixelSsrfGuard(allowPrivateNetworks: false, allowCloudMetadata: false);
        using var sp = ssrfServices.BuildServiceProvider();
        var ssrfClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("ssrf-test");
        var cloudOpts = Options.Create(new EditionOptions { Mode = EditionMode.Cloud });
        var byokEngine = new OpenAiCompatDecisionEngine(ssrfClient, cloudOpts);

        foreach (var badUrl in new[] { "http://127.0.0.1/v1", "https://127.0.0.1/v1", "http://169.254.169.254/latest/meta-data/" })
        {
            var r = await byokEngine.ScoreAsync(new DecisionRequest("test?", "{}", "stripe"), new ProviderCredentials(badUrl, "gpt-4o-mini", "sk-x"));
            Assert.True(r.Degraded);
            Assert.Null(r.Score);
        }

        // Burst isolation: 15 alerts on Endpoint A -> 10 allowed, 5 suppressed; Endpoint B unaffected
        var allowedA = 0;
        for (var i = 0; i < 15; i++)
        {
            if (burst.TryAllowImmediate(epAId, maxAlertsPerMin: 10, "invoice.payment_failed"))
            {
                allowedA++;
            }
        }

        Assert.Equal(10, allowedA);
        Assert.True(burst.TryAllowImmediate(epBId, maxAlertsPerMin: 10, "invoice.payment_failed"));
    }

    [Fact]
    public async Task AnalyticsFlush_IgnoresDeletedEndpointDeltas_WithoutPoisoningOtherEndpoints()
    {
        using var client = fixture.Factory.CreateClient();

        var epLive = await client.PostAsJsonAsync("/api/v1/endpoints", new { slug = "live-ep", preset = "stripe", ruleText = "Failed?" });
        var epLiveId = (await epLive.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var deletedId = Guid.CreateVersion7();

        using var scope = fixture.Factory.Services.CreateScope();
        var collector = scope.ServiceProvider.GetRequiredService<IAnalyticsCollector>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var now = DateTimeOffset.UtcNow;
        collector.Record(new AnalyticsSample(deletedId, now, EventRoute.Forwarded, 0.91f, 20));
        collector.Record(new AnalyticsSample(epLiveId, now, EventRoute.Forwarded, 0.95f, 15));

        // Must NOT throw 23503 FK error for deletedId and must still persist epLiveId's bucket
        await collector.FlushAsync();

        var hourBucket = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, now.UtcDateTime.Day, now.UtcDateTime.Hour, 0, 0, TimeSpan.Zero);
        var liveRow = await db.AnalyticsHourly.AsNoTracking()
            .SingleOrDefaultAsync(a => a.EndpointId == epLiveId && a.BucketHour == hourBucket);
        Assert.NotNull(liveRow);
        Assert.Equal(1, liveRow.TotalIn);
        Assert.Equal(1, liveRow.ForwardedCnt);

        var deletedRow = await db.AnalyticsHourly.AsNoTracking()
            .SingleOrDefaultAsync(a => a.EndpointId == deletedId);
        Assert.Null(deletedRow);
    }
}
