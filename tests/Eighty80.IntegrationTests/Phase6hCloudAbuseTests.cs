using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Infrastructure.Outbox;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Infrastructure.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class Phase6hCloudAbuseTests(PostgresFixture fixture)
{
    private static string ExtractCsrf(string html)
    {
        var m = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        if (!m.Success)
        {
            m = Regex.Match(html, """<meta name="csrf-token" content="([^"]+)"\s*/?>""");
        }

        Assert.True(m.Success, "Could not locate antiforgery token.");
        return m.Groups[1].Value;
    }

    private sealed class CapturingSender(ConcurrentQueue<(string Email, string Url)> sink) : IMagicLinkEmailSender
    {
        public Task SendMagicLinkAsync(string recipientEmail, string magicLinkUrl, CancellationToken ct = default)
        {
            sink.Enqueue((recipientEmail, magicLinkUrl));
            return Task.CompletedTask;
        }
    }

    private sealed class CountingEngine(string providerKey, Func<DecisionResult> handler) : IDecisionEngine
    {
        public int CallCount;
        public string ProviderKey => providerKey;

        public Task<DecisionResult> ScoreAsync(DecisionRequest request, ProviderCredentials? byok = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref CallCount);
            return Task.FromResult(handler());
        }
    }

    private sealed class StubResolver(IDictionary<string, IDecisionEngine> map) : IDecisionEngineResolver
    {
        public IDecisionEngine Resolve(string? providerKey) =>
            map.TryGetValue(providerKey ?? "", out var eng) ? eng : map[ClefFlashDecisionEngine.Key];

        public string GetDefaultProviderKey() => ClefFlashDecisionEngine.Key;
    }

    [Fact]
    public async Task Cloud_EmailCooldown_DailyEmailCap_And_RegistrationBatchCap_Work()
    {
        using var _ = fixture.Factory.CreateClient();
        var sent = new ConcurrentQueue<(string Email, string Url)>();

        // Snapshot accounts already created today by prior tests in the shared Postgres DB
        // so we can set EIGHTY80_MAX_NEW_ACCOUNTS_PER_DAY = baseline + 1 without deleting shared rows.
        int existingTodayCount;
        var dayStart = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            existingTodayCount = await db.Accounts.AsNoTracking().CountAsync(a => a.CreatedAt >= dayStart);
        }

        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:Default", fixture.ConnectionString);
                builder.UseSetting(EditionOptions.EnvironmentVariable, "Cloud");
                builder.UseSetting(SecretProtectorOptions.MasterKeyEnvVar, fixture.MasterKeyBase64);
                builder.UseSetting("EIGHTY80_AUTO_MIGRATE", "false");
                builder.UseSetting("EIGHTY80_MAX_DAILY_EMAILS", "2");
                builder.UseSetting("EIGHTY80_EMAIL_COOLDOWN_SECONDS", "120");
                builder.UseSetting("EIGHTY80_MAX_NEW_ACCOUNTS_PER_DAY", (existingTodayCount + 1).ToString());
                builder.UseSetting("EIGHTY80_ANON_ENDPOINT_HOURLY_LIMIT", "100");
                builder.UseSetting("EIGHTY80_NEW_ACCOUNT_PLAN", "early_access");
                builder.UseSetting("EIGHTY80_NEW_ACCOUNT_QUOTA", "15000");

                builder.ConfigureTestServices(services =>
                {
                    var quartzHosted = services
                        .Where(d => d.ServiceType == typeof(IHostedService) &&
                                    d.ImplementationType?.FullName?.Contains("Quartz", StringComparison.OrdinalIgnoreCase) == true)
                        .ToList();
                    foreach (var d in quartzHosted)
                    {
                        services.Remove(d);
                    }

                    services.AddSingleton<IMagicLinkEmailSender>(new CapturingSender(sent));
                });
            });

        var existingEmail = $"existing-{Guid.NewGuid():N}"[..18] + "@example.com";
        var newEmail1 = $"new1-{Guid.NewGuid():N}"[..15] + "@example.com";
        var newEmail2 = $"new2-{Guid.NewGuid():N}"[..15] + "@example.com";

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // Pre-existing account from yesterday (does not consume today's batch)
            db.Accounts.Add(new Account
            {
                Email = existingEmail,
                PlanTier = "free",
                MonthlyQuota = 500,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2)
            });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        var signinHtml = await client.GetStringAsync("/signin");
        var csrf = ExtractCsrf(signinHtml);

        // 1. Existing account allowed (email #1 of 2)
        var r1 = await client.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrf,
            ["email"] = existingEmail
        }));
        Assert.Equal("/signin?sent=1", r1.Headers.Location?.ToString());
        Assert.Single(sent);

        // 2. Duplicate within 120s returns neutral confirmation but skips sending second email
        var rDup = await client.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrf,
            ["email"] = existingEmail
        }));
        Assert.Equal("/signin?sent=1", rDup.Headers.Location?.ToString());
        Assert.Single(sent); // still 1!

        // 3. First new email allowed (email #2 of 2), registers via /auth/magic -> fills today's batch (+1)
        var rNew1 = await client.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrf,
            ["email"] = newEmail1
        }));
        Assert.Equal("/signin?sent=1", rNew1.Headers.Location?.ToString());
        Assert.Equal(2, sent.Count);

        var items = sent.ToArray();
        var magicUrl1 = items.Last().Url;
        var magicResp = await client.GetAsync(new Uri(magicUrl1).PathAndQuery);
        Assert.Equal("/my/endpoints", magicResp.Headers.Location?.ToString());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var createdAcc = await db.Accounts.AsNoTracking().SingleAsync(a => a.Email == newEmail1);
            Assert.Equal("early_access", createdAcc.PlanTier);
            Assert.Equal(15000, createdAcc.MonthlyQuota);
        }

        // Use a fresh anonymous browser jar + CSRF token for subsequent requests
        // (step 3 signed in client, which rotates antiforgery binding).
        using var anonClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });
        var anonCsrf = ExtractCsrf(await anonClient.GetStringAsync("/signin"));

        // 4. Second new email blocked by EIGHTY80_MAX_NEW_ACCOUNTS_PER_DAY on both /signin and /early-access
        var rNew2 = await anonClient.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = anonCsrf,
            ["email"] = newEmail2
        }));
        Assert.Equal("/signin?error=batch_full", rNew2.Headers.Location?.ToString());
        Assert.Equal(2, sent.Count);

        var eaHtml = await anonClient.GetStringAsync("/early-access");
        var eaCsrf = ExtractCsrf(eaHtml);
        var eaResp = await anonClient.PostAsync("/early-access", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = eaCsrf,
            ["email"] = newEmail2
        }));
        Assert.Contains(CloudMagicLinkService.BatchFullMessage, WebUtility.HtmlDecode(await eaResp.Content.ReadAsStringAsync()));
        Assert.Equal(2, sent.Count);

        // 5. Third distinct email (another existing account created yesterday) hits EIGHTY80_MAX_DAILY_EMAILS=2
        var oldEmail2 = $"old2-{Guid.NewGuid():N}"[..15] + "@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Accounts.Add(new Account { Email = oldEmail2, CreatedAt = DateTimeOffset.UtcNow.AddDays(-3) });
            await db.SaveChangesAsync();
        }

        var rCap = await anonClient.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = anonCsrf,
            ["email"] = oldEmail2
        }));
        Assert.Equal("/signin?error=capacity", rCap.Headers.Location?.ToString());
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task Cloud_AnonEndpointFloodCap_AnonEventCap_And_DailyAiTokenKillSwitch_Work()
    {
        using var _ = fixture.Factory.CreateClient();
        var managedEngine = new CountingEngine(ClefFlashDecisionEngine.Key, () => new DecisionResult(0.90f, "clef-flash", 10, 50, false, null));
        var byokEngine = new CountingEngine(OpenAiCompatDecisionEngine.Key, () => new DecisionResult(0.85f, "gpt-4o-mini", 12, 40, false, null));

        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:Default", fixture.ConnectionString);
                builder.UseSetting(EditionOptions.EnvironmentVariable, "Cloud");
                builder.UseSetting(SecretProtectorOptions.MasterKeyEnvVar, fixture.MasterKeyBase64);
                builder.UseSetting("EIGHTY80_AUTO_MIGRATE", "false");
                builder.UseSetting("EIGHTY80_ANON_ENDPOINT_HOURLY_LIMIT", "3");
                builder.UseSetting("EIGHTY80_ANON_EVENT_CAP", "3");
                builder.UseSetting("EIGHTY80_MAX_DAILY_AI_TOKENS", "100");

                builder.ConfigureTestServices(services =>
                {
                    // Remove all Quartz & background worker hosted services so this test invokes
                    // PostgresOutboxWorker.ProcessNextBatchAsync deterministically after exhausting the budget.
                    var hostedToRemove = services
                        .Where(d => d.ServiceType == typeof(IHostedService) &&
                                    ((d.ImplementationType?.FullName?.Contains("Quartz", StringComparison.OrdinalIgnoreCase) == true) ||
                                     (d.ImplementationType?.Namespace?.StartsWith("Eighty80", StringComparison.Ordinal) == true) ||
                                     (d.ImplementationFactory?.Method.DeclaringType?.FullName?.Contains("InfrastructureServiceCollectionExtensions", StringComparison.Ordinal) == true)))
                        .ToList();
                    foreach (var d in hostedToRemove)
                    {
                        services.Remove(d);
                    }

                    services.AddSingleton<IDecisionEngineResolver>(new StubResolver(new Dictionary<string, IDecisionEngine>(StringComparer.OrdinalIgnoreCase)
                    {
                        [ClefFlashDecisionEngine.Key] = managedEngine,
                        [OpenAiCompatDecisionEngine.Key] = byokEngine
                    }));
                });
            });

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        // 1. Anonymous endpoint flood cap: 3 allowed, 4th -> 429
        JsonElement firstEp = default;
        for (var i = 0; i < 3; i++)
        {
            var r = await client.PostAsJsonAsync("/api/v1/endpoints", new { slug = $"flood-{i}", preset = "generic", ruleText = "urgent?" });
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
            if (i == 0)
            {
                firstEp = await r.Content.ReadFromJsonAsync<JsonElement>();
            }
        }

        var r4 = await client.PostAsJsonAsync("/api/v1/endpoints", new { slug = "flood-4", preset = "generic", ruleText = "urgent?" });
        Assert.Equal(HttpStatusCode.TooManyRequests, r4.StatusCode);

        // 2. Per-anonymous-endpoint cap = 3: first 3 enqueue score_event, 4th & 5th stored as held (0 new score jobs)
        var epId = firstEp.GetProperty("id").GetGuid();
        var ing = firstEp.GetProperty("ingestToken").GetString()!;
        var mng = firstEp.GetProperty("manageToken").GetString()!;

        for (var i = 0; i < 5; i++)
        {
            var r = await client.PostAsync($"/in/{ing}", new StringContent($$"""{"id":"evt_cap_{{i}}","type":"alert"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(3, await db.OutboxJobs.AsNoTracking().CountAsync(j => j.EndpointId == epId && j.JobType == OutboxJobType.ScoreEvent));
            Assert.Equal(2, await db.Events.AsNoTracking().CountAsync(e => e.EndpointId == epId && e.Route == EventRoute.Held));
        }

        // Dashboard shows anonymous cap banner
        await client.PostAsJsonAsync($"/e/{epId}/session", new { token = mng });
        var dashHtml = await client.GetStringAsync($"/e/{epId}");
        Assert.Contains("Anonymous endpoints include 3 free scored events", dashHtml);

        // 3. Daily AI token kill switch: exhaust budget (100 tokens), managed clef_flash skipped while BYOK openai_compat still runs!
        var budget = factory.Services.GetRequiredService<DailyAiTokenBudget>();
        budget.RecordTokens(100);
        Assert.False(budget.HasBudget());

        Guid byokEpId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
            var now = DateTimeOffset.UtcNow;

            var byokEp = new Endpoint
            {
                Slug = $"byok-{Guid.NewGuid():N}"[..12],
                IngestTokenHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"ing_bk_{Guid.NewGuid():N}"))),
                ManageTokenHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"mng_bk_{Guid.NewGuid():N}"))),
                FeedTokenHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"fed_bk_{Guid.NewGuid():N}"))),
                Status = EndpointStatus.Active,
                SourcePreset = SourcePreset.Generic,
                AiProvider = OpenAiCompatDecisionEngine.Key,
                AiEndpointUrl = "https://openrouter.ai/api/v1",
                AiModel = "gpt-4o-mini",
                ActiveRuleVersion = 1,
                CreatedAt = now
            };
            byokEp.AiApiKeyEnc = protector.ProtectString("sk-test-byok", "endpoints", byokEp.Id, "ai_api_key_enc");
            byokEpId = byokEp.Id;

            var managedEv = new WebhookEvent { EndpointId = epId, SourceLabel = "m1", RuleVersion = 1, Route = EventRoute.Pending, ReceivedAt = now };
            var byokEv = new WebhookEvent { EndpointId = byokEpId, SourceLabel = "b1", RuleVersion = 1, Route = EventRoute.Pending, ReceivedAt = now };

            db.Endpoints.Add(byokEp);
            db.EndpointRules.Add(new EndpointRule { EndpointId = byokEpId, Version = 1, RuleText = "urgent?", RuleMode = "ai_bool", CreatedAt = now });
            // Clear any earlier queued score_event jobs for epId from step 2 so only managedEv & byokEv run here
            await db.OutboxJobs.Where(j => j.EndpointId == epId && j.Status == OutboxStatus.Queued).ExecuteDeleteAsync();
            db.Events.AddRange(managedEv, byokEv);
            db.EventPayloads.AddRange(
                new EventPayload { EventId = managedEv.Id, ReceivedAt = now, CleanedPayload = "{}" },
                new EventPayload { EventId = byokEv.Id, ReceivedAt = now, CleanedPayload = "{}" });
            var managedJob = new OutboxJob
            {
                DeliveryId = Guid.CreateVersion7(),
                JobType = OutboxJobType.ScoreEvent,
                EndpointId = epId,
                EventId = managedEv.Id,
                Status = OutboxStatus.Processing,
                LockedUntil = now.AddMinutes(1),
                Attempts = 1,
                MaxAttempts = 5,
                NextRunAt = now.AddSeconds(-5)
            };
            var byokJob = new OutboxJob
            {
                DeliveryId = Guid.CreateVersion7(),
                JobType = OutboxJobType.ScoreEvent,
                EndpointId = byokEpId,
                EventId = byokEv.Id,
                Status = OutboxStatus.Processing,
                LockedUntil = now.AddMinutes(1),
                Attempts = 1,
                MaxAttempts = 5,
                NextRunAt = now.AddSeconds(-5)
            };
            db.OutboxJobs.AddRange(managedJob, byokJob);
            await db.SaveChangesAsync();

            var worker = factory.Services.GetRequiredService<PostgresOutboxWorker>();
            await worker.ProcessClaimedJobAsync(
                new ClaimedOutboxJob(managedJob.Id, managedJob.DeliveryId, "score_event", epId, managedEv.Id, null, 1, 5),
                CancellationToken.None);
            await worker.ProcessClaimedJobAsync(
                new ClaimedOutboxJob(byokJob.Id, byokJob.DeliveryId, "score_event", byokEpId, byokEv.Id, null, 1, 5),
                CancellationToken.None);
        }

        Assert.Equal(0, managedEngine.CallCount);
        Assert.Equal(1, byokEngine.CallCount);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    [Fact]
    public async Task Playground_WithTurnstileEnabled_RejectsEmptyToken_AndAcceptsValidToken()
    {
        await using var factory = fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("EIGHTY80_EDITION", "Cloud");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(new TurnstileOptions
                {
                    SiteKey = "site-test",
                    SecretKey = "secret-test",
                    ExpectedAction = "playground_run"
                });
                services.AddSingleton(sp =>
                {
                    var opts = sp.GetRequiredService<TurnstileOptions>();
                    var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"success":true,"action":"playground_run"}""", Encoding.UTF8, "application/json")
                    }));
                    return new TurnstileValidator(http, opts);
                });
            });
        });

        using var client = factory.CreateClient();

        var missingResp = await client.PostAsJsonAsync("/api/v1/playground/run", new
        {
            preset = "stripe",
            ruleText = "Did a payment fail?",
            payloadJson = """{"type":"invoice.payment_failed","data":{"object":{"amount_due":25000,"currency":"usd"}}}""",
            ruleMode = "ai",
            turnstileToken = ""
        });
        Assert.Equal(HttpStatusCode.BadRequest, missingResp.StatusCode);
        var missingJson = await missingResp.Content.ReadAsStringAsync();
        Assert.Contains("Verification challenge is required.", missingJson);

        var okResp = await client.PostAsJsonAsync("/api/v1/playground/run", new
        {
            preset = "stripe",
            ruleText = "Did a payment fail?",
            payloadJson = """{"type":"invoice.payment_failed","data":{"object":{"amount_due":25000,"currency":"usd"}}}""",
            ruleMode = "ai",
            turnstileToken = "valid-tok-123"
        });
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
    }
}
