using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class Phase5HardeningTests(PostgresFixture fixture)
{
    private static string Sha256HexLower(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    [Fact]
    public async Task Cloud_AtomicQuota_ConcurrencyStress_15ParallelRequests_EnforcesExactLimit5()
    {
        var factory = fixture.Factory;
        var ingestToken = $"ing_stress_{Guid.NewGuid():N}";
        var manageToken = $"mng_stress_{Guid.NewGuid():N}";
        var feedToken = $"fed_stress_{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var monthStart = new DateOnly(now.Year, now.Month, 1);

        Guid accountId;
        Guid endpointId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var account = new Account
            {
                Email = $"quota-stress-{Guid.NewGuid():N}"[..24] + "@example.com",
                PlanTier = "free",
                MonthlyQuota = 5,
                CreatedAt = now
            };
            accountId = account.Id;

            var endpoint = new Endpoint
            {
                AccountId = accountId,
                Slug = $"stress-{Guid.NewGuid():N}"[..16],
                IngestTokenHash = Sha256HexLower(ingestToken),
                ManageTokenHash = Sha256HexLower(manageToken),
                FeedTokenHash = Sha256HexLower(feedToken),
                Status = EndpointStatus.Active,
                SourcePreset = SourcePreset.Generic,
                AllowlistPaths = "[\"type\",\"seq\"]",
                Threshold = 0.80f,
                ReviewFloor = 0.45f,
                MaxAlertsPerMin = 10,
                AiProvider = "rules",
                ActiveRuleVersion = 1,
                CreatedAt = now
            };
            endpointId = endpoint.Id;

            db.Accounts.Add(account);
            db.Endpoints.Add(endpoint);
            db.EndpointRules.Add(new EndpointRule
            {
                EndpointId = endpointId,
                Version = 1,
                RuleText = "type == alert",
                RuleMode = "deterministic_path",
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        // Fire 15 distinct concurrent ingest requests against monthly_quota = 5
        var tasks = Enumerable.Range(1, 15).Select(i =>
        {
            var payload = JsonSerializer.Serialize(new { type = "alert", seq = i, nonce = Guid.NewGuid().ToString("N") });
            var req = new HttpRequestMessage(HttpMethod.Post, $"/in/{ingestToken}")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            return client.SendAsync(req);
        }).ToArray();

        var responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var usage = await db.AccountUsageMonthly.AsNoTracking()
                .SingleAsync(u => u.AccountId == accountId && u.MonthStart == monthStart);
            Assert.Equal(5, usage.EventsIngested);

            var scoreJobs = await db.OutboxJobs.AsNoTracking()
                .CountAsync(j => j.EndpointId == endpointId && j.JobType == OutboxJobType.ScoreEvent);
            Assert.Equal(5, scoreJobs);

            var events = await db.Events.AsNoTracking()
                .Where(e => e.EndpointId == endpointId)
                .ToListAsync();
            Assert.Equal(15, events.Count);
            Assert.Equal(10, events.Count(e => e.Route == EventRoute.Held));
            Assert.Equal(5, events.Count(e => e.Route != EventRoute.Held));
        }
    }

    [Fact]
    public async Task Csrf_Antiforgery_RejectsBrowserPostWithoutToken_And_NoSecretsLeakInHtml()
    {
        var factory = fixture.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        const string rawHmacSecret = "whsec_phase5_super_secret_hmac_value";
        const string rawByokKey = "sk-phase5-super-secret-byok-api-key";
        const string rawDestSecret = "https://hooks.example.test/super-secret-webhook-token-xyz";

        var createResp = await client.PostAsJsonAsync("/api/v1/endpoints", new
        {
            slug = $"csrf-{Guid.NewGuid():N}"[..14],
            preset = "stripe",
            ruleText = "type == invoice.payment_failed"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var epId = created.GetProperty("id").GetGuid();
        var manageToken = created.GetProperty("manageToken").GetString()!;

        Guid eventId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
            var ep = await db.Endpoints.SingleAsync(e => e.Id == epId);
            ep.HmacSecretEnc = protector.ProtectString(rawHmacSecret, "endpoints", epId, "hmac_secret_enc");
            ep.AiApiKeyEnc = protector.ProtectString(rawByokKey, "endpoints", epId, "ai_api_key_enc");

            var destId = Guid.CreateVersion7();
            var destConfig = JsonSerializer.Serialize(new { url = rawDestSecret });
            db.Destinations.Add(new Destination
            {
                Id = destId,
                EndpointId = epId,
                Channel = DestinationChannel.Webhook,
                ConfigJsonEnc = protector.ProtectString(destConfig, "destinations", destId, "config_json_enc"),
                Enabled = true
            });

            var ev = new WebhookEvent
            {
                EndpointId = epId,
                SourceLabel = "invoice.payment_failed",
                RuleVersion = 1,
                Route = EventRoute.Quarantined,
                Score = 0.25f,
                ReceivedAt = DateTimeOffset.UtcNow
            };
            eventId = ev.Id;
            db.Events.Add(ev);
            await db.SaveChangesAsync();
        }

        // Exchange manage token for HttpOnly session cookie
        var sessResp = await client.PostAsJsonAsync($"/e/{epId}/session", new { token = manageToken });
        Assert.Equal(HttpStatusCode.OK, sessResp.StatusCode);

        // 1. POST /early-access without CSRF token -> 400
        var eaResp = await client.PostAsync("/early-access", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "csrf-test@example.com"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, eaResp.StatusCode);

        // 2. POST /e/{id}?handler=UpdateRule with valid session cookie but missing CSRF token -> 400
        var ruleResp = await client.PostAsync($"/e/{epId}?handler=UpdateRule", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["ruleText"] = "type == tampered",
            ["threshold"] = "0.80",
            ["reviewFloor"] = "0.45"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, ruleResp.StatusCode);

        // 3. POST /e/{id}/events/{eventId}/feedback without CSRF token -> 400
        var fbResp = await client.PostAsync($"/e/{epId}/events/{eventId}/feedback", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["feedback"] = "should_have_sent"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, fbResp.StatusCode);

        // 4. POST /e/{id}/settings?handler=TogglePause without CSRF token -> 400
        var pauseResp = await client.PostAsync($"/e/{epId}/settings?handler=TogglePause", new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.BadRequest, pauseResp.StatusCode);

        // 5. POST /logout without CSRF token -> 400
        var logoutResp = await client.PostAsync("/logout", new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.BadRequest, logoutResp.StatusCode);

        // 6. DELETE /api/v1/endpoints/{id} (cookie-authenticated) without CSRF token -> 400
        var delResp = await client.DeleteAsync($"/api/v1/endpoints/{epId}");
        Assert.Equal(HttpStatusCode.BadRequest, delResp.StatusCode);

        // 7. POST /api/v1/endpoints (form submit) without CSRF token -> 400
        var formCreateResp = await client.PostAsync("/api/v1/endpoints", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["preset"] = "stripe",
            ["ruleText"] = "type == test"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, formCreateResp.StatusCode);

        // 8. Secret-leak check: neither /e/{id} nor /e/{id}/settings echoes raw HMAC, BYOK key, or destination secret URL
        var dashHtml = await client.GetStringAsync($"/e/{epId}");
        var settingsHtml = await client.GetStringAsync($"/e/{epId}/settings");

        foreach (var html in new[] { dashHtml, settingsHtml })
        {
            Assert.DoesNotContain(rawHmacSecret, html, StringComparison.Ordinal);
            Assert.DoesNotContain(rawByokKey, html, StringComparison.Ordinal);
            Assert.DoesNotContain(rawDestSecret, html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Playground_ScoresSubmittedPayloadAndPlainEnglishRule_And_DocsPagesRenderWithCsp()
    {
        using var client = fixture.Factory.CreateClient();

        // 1. Stripe declined $250 -> forwarded (demo mode, email scrubbed)
        var declinedResp = await client.PostAsJsonAsync("/api/v1/playground/run", new
        {
            preset = "stripe",
            ruleMode = "ai",
            ruleText = "Did a payment over $100 fail?",
            payloadJson = """{"type":"invoice.payment_failed","data":{"object":{"status":"open","amount_due":25000,"customer_email":"vip@acme.example"}}}""",
            turnstileToken = ""
        });
        Assert.Equal(HttpStatusCode.OK, declinedResp.StatusCode);
        var declined = await declinedResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("forwarded", declined.GetProperty("route").GetString());
        Assert.True(declined.GetProperty("isSimulated").GetBoolean());
        Assert.Equal("demo", declined.GetProperty("provider").GetString());
        Assert.True(declined.GetProperty("score").GetDouble() >= 0.85);
        Assert.DoesNotContain("vip@acme.example", declined.GetProperty("cleanedPayload").GetString());
        Assert.False(string.IsNullOrWhiteSpace(declined.GetProperty("simulationNote").GetString()));
        Assert.True(declined.GetProperty("filteredFieldCount").GetInt32() >= 1);

        // 2. Same preset key ("stripe"), different submitted payload ($19 succeeded) -> quarantined (no stale desync)
        var smallResp = await client.PostAsJsonAsync("/api/v1/playground/run", new
        {
            preset = "stripe",
            ruleMode = "ai",
            ruleText = "Did a payment over $100 fail?",
            payloadJson = """{"type":"charge.succeeded","data":{"object":{"status":"succeeded","amount":1900}}}""",
            turnstileToken = ""
        });
        Assert.Equal(HttpStatusCode.OK, smallResp.StatusCode);
        var small = await smallResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("quarantined", small.GetProperty("route").GetString());
        Assert.True(small.GetProperty("score").GetDouble() <= 0.20);

        // 3. GitHub leaked secret -> redacted before scoring & routed to forwarded
        var secretResp = await client.PostAsJsonAsync("/api/v1/playground/run", new
        {
            preset = "github",
            ruleMode = "ai",
            ruleText = "Does this issue report a leaked credential or security bug?",
            payloadJson = """{"action":"opened","repository":{"full_name":"acme/api"},"issue":{"title":"Leaked API key sk-live-9x8a7b6c5d4e3f2a in repo"}}""",
            turnstileToken = ""
        });
        Assert.Equal(HttpStatusCode.OK, secretResp.StatusCode);
        var secret = await secretResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("forwarded", secret.GetProperty("route").GetString());
        Assert.DoesNotContain("sk-live-9x8a7b6c5d4e3f2a", secret.GetProperty("cleanedPayload").GetString());
        Assert.True(secret.GetProperty("redactionCount").GetInt32() >= 1);

        // 4. Docs & use-cases routes return 200 OK with strict CSP nonce (no unsafe-inline)
        foreach (var path in new[] { "/docs", "/docs/quickstart", "/docs/stripe", "/docs/self-hosting", "/use-cases" })
        {
            var resp = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var csp = string.Join(" ", resp.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("'nonce-", csp);
            Assert.DoesNotContain("unsafe-inline", csp);
        }
    }

    [Fact]
    public async Task FilteredFeed_EventExport_And_FeedbackDoesNotDoubleCountRouteTotals()
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        // Unauthenticated browser GET /admin/notify redirects to /login instead of blank 401
        var notifyRedirect = await client.GetAsync("/admin/notify");
        Assert.Equal(HttpStatusCode.Redirect, notifyRedirect.StatusCode);
        Assert.Contains("/login?ReturnUrl=", notifyRedirect.Headers.Location?.ToString());

        // Create endpoint & exchange session cookie
        var createResp = await client.PostAsJsonAsync("/api/v1/endpoints", new
        {
            slug = $"p5d-{Guid.NewGuid():N}"[..14],
            preset = "stripe",
            ruleText = "Did a payment over $100 fail?"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var epId = created.GetProperty("id").GetGuid();
        var manageToken = created.GetProperty("manageToken").GetString()!;
        var feedToken = created.GetProperty("feedToken").GetString()!;

        var sessResp = await client.PostAsJsonAsync($"/e/{epId}/session", new { token = manageToken });
        Assert.Equal(HttpStatusCode.OK, sessResp.StatusCode);

        var t0 = new DateTimeOffset(2026, 12, 28, 5, 0, 0, TimeSpan.Zero);
        Guid fwdId, revId, quarId;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var fwd = new WebhookEvent { EndpointId = epId, SourceLabel = "invoice.payment_failed", RuleVersion = 1, Route = EventRoute.Forwarded, Score = 0.92f, ReceivedAt = t0 };
            var rev = new WebhookEvent { EndpointId = epId, SourceLabel = "invoice.payment_failed", RuleVersion = 1, Route = EventRoute.Review, Score = 0.58f, ReceivedAt = t0.AddMinutes(5) };
            var quar = new WebhookEvent { EndpointId = epId, SourceLabel = "charge.succeeded", RuleVersion = 1, Route = EventRoute.Quarantined, Score = 0.04f, ReceivedAt = t0.AddMinutes(10) };
            fwdId = fwd.Id;
            revId = rev.Id;
            quarId = quar.Id;
            db.Events.AddRange(fwd, rev, quar);
            db.EventPayloads.AddRange(
                new EventPayload { EventId = fwdId, ReceivedAt = fwd.ReceivedAt, CleanedPayload = """{"k":"fwd"}""" },
                new EventPayload { EventId = revId, ReceivedAt = rev.ReceivedAt, CleanedPayload = """{"k":"rev"}""" },
                new EventPayload { EventId = quarId, ReceivedAt = quar.ReceivedAt, CleanedPayload = """{"k":"quar"}""" });
            await db.SaveChangesAsync();

            var collector = scope.ServiceProvider.GetRequiredService<IAnalyticsCollector>();
            collector.Record(new AnalyticsSample(epId, fwd.ReceivedAt, EventRoute.Forwarded, 0.92f, 200));
            collector.Record(new AnalyticsSample(epId, rev.ReceivedAt, EventRoute.Review, 0.58f, 210));
            collector.Record(new AnalyticsSample(epId, quar.ReceivedAt, EventRoute.Quarantined, 0.04f, 190));
            await collector.FlushAsync();
        }

        // Filtered JSON Feed: default (fwd+rev), quarantined, review, all, since
        var defResp = await client.GetAsync($"/feed/{feedToken}.json");
        var quarResp = await client.GetAsync($"/feed/{feedToken}.json?route=quarantined");
        var revResp = await client.GetAsync($"/feed/{feedToken}.json?route=review");
        var allResp = await client.GetAsync($"/feed/{feedToken}.json?route=all");
        var sinceResp = await client.GetAsync($"/feed/{feedToken}.json?route=all&since={Uri.EscapeDataString(t0.AddMinutes(9).ToString("O"))}");

        Assert.Equal(2, (await defResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").GetArrayLength());
        Assert.Equal(1, (await quarResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").GetArrayLength());
        Assert.Equal(1, (await revResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").GetArrayLength());
        Assert.Equal(3, (await allResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").GetArrayLength());
        Assert.Equal(1, (await sinceResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").GetArrayLength());

        Assert.NotEqual(defResp.Headers.ETag?.Tag, quarResp.Headers.ETag?.Tag);
        Assert.NotEqual(defResp.Headers.ETag?.Tag, allResp.Headers.ETag?.Tag);

        // JSON & CSV export with Content-Disposition: attachment (including empty query params regression)
        var expJson = await client.GetAsync($"/e/{epId}/events/export?format=json&RouteFilter=quarantined&MinScore=&MaxScore=&FromDate=&FeedbackFilter=");
        Assert.Equal(HttpStatusCode.OK, expJson.StatusCode);
        Assert.Contains("attachment", expJson.Content.Headers.ContentDisposition?.ToString());
        Assert.Equal(1, (await expJson.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("count").GetInt32());

        var expCsv = await client.GetAsync($"/e/{epId}/events/export?format=csv&route=all&MinScore=&MaxScore=&FromDate=");
        Assert.Equal(HttpStatusCode.OK, expCsv.StatusCode);
        Assert.Contains("attachment", expCsv.Content.Headers.ContentDisposition?.ToString());
        var csvText = await expCsv.Content.ReadAsStringAsync();
        Assert.Contains("id,received_at,source_label,route,score", csvText);
        Assert.Contains("charge.succeeded", csvText);

        // Feedback POST returns valid HTML5 hx-swap-oob <span> (never bare <td>) and does NOT double-count QuarantinedCnt
        var eventsHtml = await client.GetStringAsync($"/e/{epId}/events");
        var csrfMatch = System.Text.RegularExpressions.Regex.Match(eventsHtml, """<meta name="csrf-token" content="([^"]+)"\s*/?>""");
        var fbReq = new HttpRequestMessage(HttpMethod.Post, $"/e/{epId}/events/{quarId}/feedback")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["feedback"] = "correctly_dropped" })
        };
        fbReq.Headers.Add("RequestVerificationToken", csrfMatch.Groups[1].Value);
        var fbResp = await client.SendAsync(fbReq);
        Assert.Equal(HttpStatusCode.OK, fbResp.StatusCode);
        var fbHtml = await fbResp.Content.ReadAsStringAsync();
        Assert.Contains($"<span id=\"ev-fb-{quarId}\" hx-swap-oob=\"true\">correctly_dropped</span>", fbHtml);
        Assert.DoesNotContain($"<td id=\"ev-fb-{quarId}\"", fbHtml);

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.AnalyticsHourly.AsNoTracking()
                .SingleAsync(a => a.EndpointId == epId && a.BucketHour == t0);
            Assert.Equal(3, row.TotalIn);
            Assert.Equal(1, row.QuarantinedCnt); // NOT double-counted to 2!
            Assert.Equal(1, row.FeedbackFp);
        }
    }
}
