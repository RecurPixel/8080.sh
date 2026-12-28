using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Infrastructure.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class Phase6eCloudOpsTests(PostgresFixture fixture)
{
    private static string Sha256HexLower(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string ExtractCsrfToken(string html)
    {
        var match = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        if (!match.Success)
        {
            match = Regex.Match(html, """<meta name="csrf-token" content="([^"]+)"\s*/?>""");
        }

        Assert.True(match.Success, "Could not find antiforgery token in HTML.");
        return match.Groups[1].Value;
    }

    [Fact]
    public async Task Cloud_WithoutOperatorCredentials_Returns404_OnOpsRoutes()
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/ops")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/ops/login")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/ops/login", new { email = "ops@8080.sh", password = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/ops/logout", new FormUrlEncodedContent([]))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/notify")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/endpoints")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/login")).StatusCode);
    }

    [Fact]
    public async Task Cloud_WithOperatorCredentials_AuthenticatesOps_UnlocksNotify_RejectsCloudUser_AndRateLimits()
    {
        // Ensure schema is migrated by primary Cloud fixture
        using var _ = fixture.Factory.CreateClient();

        await using var opsFactory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:Default", fixture.ConnectionString);
                builder.UseSetting(EditionOptions.EnvironmentVariable, "Cloud");
                builder.UseSetting(SecretProtectorOptions.MasterKeyEnvVar, fixture.MasterKeyBase64);
                builder.UseSetting("EIGHTY80_AUTO_MIGRATE", "false");
                builder.UseSetting("EIGHTY80_ADMIN_EMAIL", "ops@8080.sh");
                builder.UseSetting("EIGHTY80_ADMIN_PASSWORD", "CloudOps#2026");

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

        var now = DateTimeOffset.UtcNow;
        var currentHour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        var freeEmail = $"ops-free-{Guid.NewGuid():N}"[..18] + "@example.com";
        var proEmail = $"ops-pro-{Guid.NewGuid():N}"[..17] + "@example.com";
        const string secretPayload = """{"secret_marker":"do_not_expose_in_ops_payload"}""";

        using (var scope = opsFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var accFree = new Account { Email = freeEmail, PlanTier = "free", MonthlyQuota = 500, CreatedAt = now };
            var accPro = new Account { Email = proEmail, PlanTier = "pro", MonthlyQuota = 15000, CreatedAt = now };

            var epPerm = new Endpoint
            {
                AccountId = accPro.Id,
                Slug = $"ops-perm-{Guid.NewGuid():N}"[..14],
                IngestTokenHash = Sha256HexLower($"ing_p_{Guid.NewGuid():N}"),
                ManageTokenHash = Sha256HexLower($"mng_p_{Guid.NewGuid():N}"),
                FeedTokenHash = Sha256HexLower($"fed_p_{Guid.NewGuid():N}"),
                Status = EndpointStatus.Active,
                SourcePreset = SourcePreset.Stripe,
                AiProvider = "default",
                ActiveRuleVersion = 1,
                ExpiresAt = null,
                CreatedAt = now
            };
            var epTemp = new Endpoint
            {
                AccountId = null,
                Slug = $"ops-temp-{Guid.NewGuid():N}"[..14],
                IngestTokenHash = Sha256HexLower($"ing_t_{Guid.NewGuid():N}"),
                ManageTokenHash = Sha256HexLower($"mng_t_{Guid.NewGuid():N}"),
                FeedTokenHash = Sha256HexLower($"fed_t_{Guid.NewGuid():N}"),
                Status = EndpointStatus.Active,
                SourcePreset = SourcePreset.Generic,
                AiProvider = "default",
                ActiveRuleVersion = 1,
                ExpiresAt = now.AddHours(24),
                CreatedAt = now
            };

            var ev = new WebhookEvent
            {
                EndpointId = epPerm.Id,
                SourceLabel = "invoice.payment_failed",
                RuleVersion = 1,
                Route = EventRoute.Forwarded,
                Score = 0.91f,
                TokensIn = 420,
                DecisionMs = 250,
                ReceivedAt = now
            };

            db.Accounts.AddRange(accFree, accPro);
            db.Endpoints.AddRange(epPerm, epTemp);
            db.Events.Add(ev);
            db.EventPayloads.Add(new EventPayload { EventId = ev.Id, ReceivedAt = now, CleanedPayload = secretPayload });
            db.AnalyticsHourly.Add(new AnalyticsHourly
            {
                EndpointId = epPerm.Id,
                BucketHour = currentHour,
                TotalIn = 5,
                ForwardedCnt = 2,
                QuarantinedCnt = 3,
                FailedDeliveries = 1,
                DecisionMsSum = 1000,
                ScoredCnt = 4
            });
            await db.SaveChangesAsync();
        }

        using var client = opsFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        // 1. Unauthenticated gates: /admin/notify, /admin/endpoints, /login -> 404; /ops/login -> 200; / does not list /ops
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/notify")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/endpoints")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/login")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/ops/login")).StatusCode);
        var homeHtml = await client.GetStringAsync("/");
        Assert.DoesNotContain("href=\"/ops\"", homeHtml, StringComparison.OrdinalIgnoreCase);

        // 2. CloudUser session cookie is rejected from /ops (403) and /admin/notify (404)
        string userMagicToken;
        using (var scope = opsFactory.Services.CreateScope())
        {
            var ml = scope.ServiceProvider.GetRequiredService<CloudMagicLinkService>();
            userMagicToken = ml.CreateToken(freeEmail);
        }

        var magicResp = await client.GetAsync($"/auth/magic?token={Uri.EscapeDataString(userMagicToken)}");
        Assert.Equal(HttpStatusCode.Redirect, magicResp.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/ops")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/notify")).StatusCode);

        // 3. Invalid operator login -> 401
        var badOps = await client.PostAsJsonAsync("/ops/login", new { email = "ops@8080.sh", password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, badOps.StatusCode);

        // 4. Valid operator login -> 200 + HttpOnly; SameSite=Strict 8080_ops cookie
        var okOps = await client.PostAsJsonAsync("/ops/login", new { email = "ops@8080.sh", password = "CloudOps#2026" });
        Assert.Equal(HttpStatusCode.OK, okOps.StatusCode);
        Assert.Contains(okOps.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith("8080_ops=", StringComparison.Ordinal) &&
                 c.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
                 c.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));

        // 5. /ops renders 200 with accurate metrics, breaker states, accounts, and ZERO raw webhook payloads
        long expectedTokensIn;
        using (var scope = opsFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var since24h = DateTimeOffset.UtcNow.AddHours(-24);
            expectedTokensIn = await db.Events.AsNoTracking()
                .Where(e => e.ReceivedAt >= since24h)
                .SumAsync(e => (long?)e.TokensIn) ?? 0L;
        }

        Assert.True(expectedTokensIn >= 420);
        var opsResp = await client.GetAsync("/ops");
        Assert.Equal(HttpStatusCode.OK, opsResp.StatusCode);
        var opsHtml = await opsResp.Content.ReadAsStringAsync();
        Assert.Contains(freeEmail, opsHtml);
        Assert.Contains(proEmail, opsHtml);
        Assert.Contains(expectedTokensIn.ToString(), opsHtml);
        Assert.Contains("clef_flash", opsHtml);
        Assert.Contains("jev", opsHtml);
        Assert.DoesNotContain("do_not_expose_in_ops_payload", opsHtml);

        // 6. /admin/notify unlocks (200) for CloudOperator
        var notifyResp = await client.GetAsync("/admin/notify");
        Assert.Equal(HttpStatusCode.OK, notifyResp.StatusCode);

        // 7. POST /ops/logout clears 8080_ops cookie -> /admin/notify returns 404 again
        var logoutCsrf = ExtractCsrfToken(opsHtml);
        var logoutResp = await client.PostAsync("/ops/logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = logoutCsrf
        }));
        Assert.Equal(HttpStatusCode.Redirect, logoutResp.StatusCode);
        Assert.Equal("/ops/login", logoutResp.Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/notify")).StatusCode);

        // 8. Brute-force POST /ops/login hits 429 rate limit (permit limit 5/min; 2 used above)
        var lastStatus = HttpStatusCode.Unauthorized;
        for (var i = 0; i < 6; i++)
        {
            var r = await client.PostAsJsonAsync("/ops/login", new { email = "ops@8080.sh", password = "wrong" });
            lastStatus = r.StatusCode;
            if (lastStatus == HttpStatusCode.TooManyRequests)
            {
                break;
            }
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, lastStatus);
    }
}
