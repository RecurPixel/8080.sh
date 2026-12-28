using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Jobs;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class Phase4EditionBillingAndJobsTests(PostgresFixture fixture)
{
    private static string SignPaddle(string body, DateTimeOffset ts, string secret)
    {
        var unix = ts.ToUnixTimeSeconds();
        var mac = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"{unix}:{body}"));
        return $"ts={unix};h1={Convert.ToHexStringLower(mac)}";
    }

    private static string Sha256HexLower(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    [Fact]
    public async Task Cloud_PaddleWebhook_EarlyAccess_RetentionJobs_And_GdprDelete_Work()
    {
        var factory = fixture.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        // 1. Early Access claims an active anonymous endpoint via session cookie
        var createResp = await client.PostAsJsonAsync("/api/v1/endpoints", new
        {
            slug = $"ea-{Guid.NewGuid():N}"[..14],
            preset = "stripe",
            ruleText = "type == invoice.payment_failed"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var epId = created.GetProperty("id").GetGuid();
        var manageToken = created.GetProperty("manageToken").GetString()!;

        var sessResp = await client.PostAsJsonAsync($"/e/{epId}/session", new { token = manageToken });
        Assert.Equal(HttpStatusCode.OK, sessResp.StatusCode);

        var eaGet = await client.GetStringAsync("/early-access");
        var csrfMatch = Regex.Match(eaGet, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        var csrf = csrfMatch.Groups[1].Value;
        var email = $"founder-{Guid.NewGuid():N}"[..18] + "@example.com";

        var eaPost = await client.PostAsync("/early-access", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrf,
            ["email"] = email
        }));
        Assert.Equal(HttpStatusCode.OK, eaPost.StatusCode);

        Guid accountId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var acc = await db.Accounts.AsNoTracking().SingleAsync(a => a.Email == email.ToLowerInvariant());
            accountId = acc.Id;
            var ep = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == epId);
            Assert.Equal(accountId, ep.AccountId);
            Assert.Null(ep.ExpiresAt);

            // Restore an expiry to prove Paddle active webhook clears it
            await db.Endpoints.Where(e => e.Id == epId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.ExpiresAt, DateTimeOffset.UtcNow.AddHours(12)));
        }

        // 2. Paddle v2 webhook: bad signature -> 401
        var now = DateTimeOffset.UtcNow;
        var subBody = JsonSerializer.Serialize(new
        {
            event_id = $"evt_pro_{Guid.NewGuid():N}",
            event_type = "subscription.activated",
            occurred_at = now.ToString("O"),
            data = new
            {
                id = "sub_test_1",
                customer_id = "ctm_test_1",
                status = "active",
                items = new[] { new { price = new { id = "pri_pro_monthly" } } },
                custom_data = new { account_id = accountId.ToString("D") }
            }
        });

        var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/billing/paddle/webhook")
        {
            Content = new StringContent(subBody, Encoding.UTF8, "application/json")
        };
        badReq.Headers.Add("Paddle-Signature", $"ts={now.ToUnixTimeSeconds()};h1={new string('0', 64)}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(badReq)).StatusCode);

        // Valid signature upgrades to pro (15_000) & clears expires_at
        var goodReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/billing/paddle/webhook")
        {
            Content = new StringContent(subBody, Encoding.UTF8, "application/json")
        };
        goodReq.Headers.Add("Paddle-Signature", SignPaddle(subBody, now, PostgresFixture.PaddleWebhookSecret));
        var goodResp = await client.SendAsync(goodReq);
        Assert.Equal(HttpStatusCode.OK, goodResp.StatusCode);
        Assert.Equal("Applied", (await goodResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var acc = await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == accountId);
            Assert.Equal("pro", acc.PlanTier);
            Assert.Equal(15_000, acc.MonthlyQuota);
            Assert.Null((await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == epId)).ExpiresAt);
        }

        // Duplicate event_id is a no-op
        var dupReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/billing/paddle/webhook")
        {
            Content = new StringContent(subBody, Encoding.UTF8, "application/json")
        };
        dupReq.Headers.Add("Paddle-Signature", SignPaddle(subBody, now, PostgresFixture.PaddleWebhookSecret));
        var dupResp = await client.SendAsync(dupReq);
        Assert.Equal("Duplicate", (await dupResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());

        // Older occurred_at event is ignored (out-of-order guard)
        var olderBody = JsonSerializer.Serialize(new
        {
            event_id = $"evt_old_{Guid.NewGuid():N}",
            event_type = "subscription.canceled",
            occurred_at = now.AddMinutes(-10).ToString("O"),
            data = new
            {
                id = "sub_test_1",
                customer_id = "ctm_test_1",
                status = "canceled",
                custom_data = new { account_id = accountId.ToString("D") }
            }
        });
        var olderReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/billing/paddle/webhook")
        {
            Content = new StringContent(olderBody, Encoding.UTF8, "application/json")
        };
        olderReq.Headers.Add("Paddle-Signature", SignPaddle(olderBody, now, PostgresFixture.PaddleWebhookSecret));
        var olderResp = await client.SendAsync(olderReq);
        Assert.Equal("StaleIgnored", (await olderResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal("pro", (await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == accountId)).PlanTier);
        }

        // 3. ExpiredEndpointPurgeJob removes expired anonymous endpoints + partitioned event_payloads
        Guid expiredEpId;
        Guid expiredEventId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var expEp = new Endpoint
            {
                Slug = $"exp-{Guid.NewGuid():N}"[..14],
                IngestTokenHash = Sha256HexLower($"ing_{Guid.NewGuid():N}"),
                ManageTokenHash = Sha256HexLower($"mng_{Guid.NewGuid():N}"),
                FeedTokenHash = Sha256HexLower($"fed_{Guid.NewGuid():N}"),
                ExpiresAt = now.AddHours(-1)
            };
            expiredEpId = expEp.Id;
            var expEv = new WebhookEvent
            {
                EndpointId = expEp.Id,
                SourceLabel = "expired",
                RuleVersion = 1,
                Route = EventRoute.Quarantined,
                ReceivedAt = now
            };
            expiredEventId = expEv.Id;
            db.Endpoints.Add(expEp);
            db.Events.Add(expEv);
            db.EventPayloads.Add(new EventPayload { EventId = expEv.Id, ReceivedAt = now, CleanedPayload = "{}" });
            await db.SaveChangesAsync();
        }

        var purgeJob = ActivatorUtilities.CreateInstance<ExpiredEndpointPurgeJob>(factory.Services);
        var purged = await purgeJob.PurgeExpiredAsync();
        Assert.True(purged >= 1);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Endpoints.AsNoTracking().AnyAsync(e => e.Id == expiredEpId));
            Assert.False(await db.EventPayloads.AsNoTracking().AnyAsync(p => p.EventId == expiredEventId));
            Assert.True(await db.Endpoints.AsNoTracking().AnyAsync(e => e.Id == epId)); // active preserved
        }

        // 4. EventMetadataRetentionJob deletes aged events (>30d)
        Guid agedEventId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var agedEv = new WebhookEvent
            {
                EndpointId = epId,
                SourceLabel = "aged",
                RuleVersion = 1,
                Route = EventRoute.Quarantined,
                ReceivedAt = now.AddDays(-45)
            };
            agedEventId = agedEv.Id;
            db.Events.Add(agedEv);
            await db.SaveChangesAsync();
        }

        var retentionJob = ActivatorUtilities.CreateInstance<EventMetadataRetentionJob>(factory.Services);
        Assert.True(await retentionJob.PurgeAgedEventsAsync() >= 1);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Events.AsNoTracking().AnyAsync(e => e.Id == agedEventId));
        }

        // 5. GDPR hard-delete removes account + linked endpoints + event_payloads
        Guid accEventId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var ev = new WebhookEvent
            {
                EndpointId = epId,
                SourceLabel = "gdpr",
                RuleVersion = 1,
                Route = EventRoute.Forwarded,
                ReceivedAt = now
            };
            accEventId = ev.Id;
            db.Events.Add(ev);
            db.EventPayloads.Add(new EventPayload { EventId = ev.Id, ReceivedAt = now, CleanedPayload = """{"gdpr":true}""" });
            await db.SaveChangesAsync();
        }

        var delAccReq = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/account");
        delAccReq.Headers.Add("X-Manage-Token", manageToken);
        var delAccResp = await client.SendAsync(delAccReq);
        Assert.Equal(HttpStatusCode.NoContent, delAccResp.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Accounts.AsNoTracking().AnyAsync(a => a.Id == accountId));
            Assert.False(await db.Endpoints.AsNoTracking().AnyAsync(e => e.Id == epId));
            Assert.False(await db.EventPayloads.AsNoTracking().AnyAsync(p => p.EventId == accEventId));
        }
    }

    [Fact]
    public async Task SelfHosted_AdminLogin_RateLimit_And_DisabledPaddle_Work()
    {
        var tempKeysDir = Path.Combine(Path.GetTempPath(), $"8080-dp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempKeysDir);

        try
        {
            // Ensure schema is migrated by the primary Cloud fixture before starting SelfHosted factory
            using var _ = fixture.Factory.CreateClient();

            await using var selfFactory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseEnvironment("Production");
                    builder.UseSetting("ConnectionStrings:Default", fixture.ConnectionString);
                    builder.UseSetting(EditionOptions.EnvironmentVariable, "SelfHosted");
                    builder.UseSetting(SecretProtectorOptions.MasterKeyEnvVar, fixture.MasterKeyBase64);
                    builder.UseSetting("EIGHTY80_AUTO_MIGRATE", "false");
                    builder.UseSetting("EIGHTY80_KEY_RING_PATH", tempKeysDir);
                    builder.UseSetting("EIGHTY80_ADMIN_EMAIL", "admin@self.local");
                    builder.UseSetting("EIGHTY80_ADMIN_PASSWORD", "LocalAdmin#2026");

                    // Avoid Quartz 3.x static LogProvider conflict with the shared Cloud fixture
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
                    });
                });

            using var client = selfFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                HandleCookies = true,
                AllowAutoRedirect = false
            });

            // Paddle billing disabled in SelfHosted (404)
            var paddleResp = await client.PostAsync("/api/v1/billing/paddle/webhook", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, paddleResp.StatusCode);

            // Invalid credentials -> 401
            var badLogin = await client.PostAsJsonAsync("/login", new { email = "admin@self.local", password = "wrong" });
            Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

            // Valid login -> 200 OK with HttpOnly admin cookie
            var okLogin = await client.PostAsJsonAsync("/login", new { email = "admin@self.local", password = "LocalAdmin#2026" });
            Assert.Equal(HttpStatusCode.OK, okLogin.StatusCode);
            Assert.Contains(okLogin.Headers.GetValues("Set-Cookie"), c => c.Contains("8080_admin=") && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));

            // Admin cookie unlocks /admin/endpoints and /admin/notify
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/endpoints")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/notify")).StatusCode);

            // Admin can access any /e/{id} directly without per-endpoint #token
            var createEp = await client.PostAsJsonAsync("/api/v1/endpoints", new { slug = "self-ep", preset = "generic", ruleText = "type == ping" });
            var epId = (await createEp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/e/{epId}")).StatusCode);

            // Brute-force login attempts hit 429 rate limiter (permit limit 5/min; 2 already used above)
            HttpStatusCode lastStatus = HttpStatusCode.Unauthorized;
            for (var i = 0; i < 6; i++)
            {
                var r = await client.PostAsJsonAsync("/login", new { email = "admin@self.local", password = "wrong" });
                lastStatus = r.StatusCode;
                if (lastStatus == HttpStatusCode.TooManyRequests)
                {
                    break;
                }
            }

            Assert.Equal(HttpStatusCode.TooManyRequests, lastStatus);
        }
        finally
        {
            if (Directory.Exists(tempKeysDir))
            {
                Directory.Delete(tempKeysDir, recursive: true);
            }
        }
    }
}
