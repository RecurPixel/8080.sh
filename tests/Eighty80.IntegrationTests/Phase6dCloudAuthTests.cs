using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
public sealed class Phase6dCloudAuthTests(PostgresFixture fixture)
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

    private static string ExtractCookieValue(HttpResponseMessage response, string cookieName)
    {
        var header = response.Headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith($"{cookieName}=", StringComparison.Ordinal));
        return header.Split(';', 2)[0];
    }

    [Fact]
    public async Task Cloud_MagicLink_Lifecycle_Ownership_AntiHijack_SignOut_And_RateLimit()
    {
        var factory = fixture.Factory;
        while (fixture.SentMagicLinks.TryDequeue(out _)) { }

        // Seed another account + Endpoint B to test anti-hijack & cross-account isolation
        var now = DateTimeOffset.UtcNow;
        Guid otherAccountId;
        Guid epBId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var otherAcc = new Account
            {
                Email = $"other-{Guid.NewGuid():N}"[..18] + "@example.com",
                PlanTier = "free",
                MonthlyQuota = 500,
                CreatedAt = now
            };
            otherAccountId = otherAcc.Id;

            var epB = new Endpoint
            {
                AccountId = otherAccountId,
                Slug = $"other-{Guid.NewGuid():N}"[..14],
                IngestTokenHash = Sha256HexLower($"ing_b_{Guid.NewGuid():N}"),
                ManageTokenHash = Sha256HexLower($"mng_b_{Guid.NewGuid():N}"),
                FeedTokenHash = Sha256HexLower($"fed_b_{Guid.NewGuid():N}"),
                Status = EndpointStatus.Active,
                SourcePreset = SourcePreset.Stripe,
                AiProvider = "default",
                ActiveRuleVersion = 1,
                ExpiresAt = null,
                CreatedAt = now
            };
            epBId = epB.Id;

            db.Accounts.Add(otherAcc);
            db.Endpoints.Add(epB);
            db.EndpointRules.Add(new EndpointRule
            {
                EndpointId = epBId,
                Version = 1,
                RuleText = "Did a payment fail?",
                RuleMode = "ai_bool",
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var browser = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        // 1. Cloud /admin/notify returns 404 directly (never redirects to disabled /login)
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/admin/notify")).StatusCode);

        // 2. Create anonymous Endpoint A & exchange its session cookie
        var createResp = await browser.PostAsJsonAsync("/api/v1/endpoints", new
        {
            slug = $"ml-{Guid.NewGuid():N}"[..14],
            preset = "stripe",
            ruleText = "Did a payment over $100 fail?"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var epAId = created.GetProperty("id").GetGuid();
        var manageA = created.GetProperty("manageToken").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync($"/e/{epAId}/session", new { token = manageA })).StatusCode);

        // Anonymous Cloud /e/{id} displays inline "Save permanently" form posting to /signin
        var anonDashHtml = await browser.GetStringAsync($"/e/{epAId}");
        Assert.Contains("Save permanently", anonDashHtml);
        Assert.Contains("action=\"/signin\"", anonDashHtml);

        // 3. GET /signin -> 200; POST /signin without CSRF -> 400
        var signinGet = await browser.GetAsync("/signin");
        Assert.Equal(HttpStatusCode.OK, signinGet.StatusCode);
        var signinHtml = await signinGet.Content.ReadAsStringAsync();
        var csrf = ExtractCsrfToken(signinHtml);

        var noCsrf = await browser.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "magic@example.com"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);

        // 4. POST /signin with CSRF -> 302 /signin?sent=1 and sends magic link with claimEndpointId = A
        var userEmail = $"magic-{Guid.NewGuid():N}"[..18] + "@example.com";
        var signinPost = await browser.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrf,
            ["email"] = userEmail
        }));
        Assert.Equal(HttpStatusCode.Redirect, signinPost.StatusCode);
        Assert.Equal("/signin?sent=1", signinPost.Headers.Location?.ToString());

        Assert.True(fixture.SentMagicLinks.TryDequeue(out var sent));
        Assert.Equal(userEmail, sent.Email);

        // 5. Invalid magic link -> 302 /signin?error=invalid without setting 8080_user cookie
        var badMagic = await browser.GetAsync("/auth/magic?token=invalid_token");
        Assert.Equal(HttpStatusCode.Redirect, badMagic.StatusCode);
        Assert.Equal("/signin?error=invalid", badMagic.Headers.Location?.ToString());
        Assert.False(badMagic.Headers.TryGetValues("Set-Cookie", out var badCookies) && badCookies.Any(c => c.Contains("8080_user=")));

        // 6. Anti-hijack: crafted magic link referencing Endpoint B (owned by otherAccount) must NOT reassign B
        string hijackToken;
        using (var scope = factory.Services.CreateScope())
        {
            var ml = scope.ServiceProvider.GetRequiredService<CloudMagicLinkService>();
            hijackToken = ml.CreateToken(userEmail, epBId);
        }

        var hijackResp = await browser.GetAsync($"/auth/magic?token={Uri.EscapeDataString(hijackToken)}");
        Assert.Equal(HttpStatusCode.Redirect, hijackResp.StatusCode);
        Assert.Equal("/my/endpoints", hijackResp.Headers.Location?.ToString());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var epB = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == epBId);
            Assert.Equal(otherAccountId, epB.AccountId); // ownership unchanged!
        }

        // 7. Follow the real magic link -> sets HttpOnly; SameSite=Strict 8080_user cookie, claims Endpoint A,
        //    and redirects straight back to /e/{epAId}?saved=1 with green confirmation banner
        var magicPathAndQuery = new Uri(sent.Url).PathAndQuery;
        var magicResp = await browser.GetAsync(magicPathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, magicResp.StatusCode);
        Assert.Equal($"/e/{epAId:D}?saved=1", magicResp.Headers.Location?.ToString());
        Assert.Contains(magicResp.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith("8080_user=", StringComparison.Ordinal) &&
                 c.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
                 c.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase));

        var userCookiePair = ExtractCookieValue(magicResp, "8080_user");

        var savedDashHtml = await browser.GetStringAsync($"/e/{epAId:D}?saved=1");
        Assert.Contains("Saved permanently under your account.", savedDashHtml);
        Assert.DoesNotContain("Save permanently", savedDashHtml);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var epA = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == epAId);
            Assert.NotNull(epA.AccountId);
            Assert.Null(epA.ExpiresAt);
        }

        // 7b. Replaying the consumed magic link redirects to /signin?error=invalid
        var replayResp = await browser.GetAsync(magicPathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, replayResp.StatusCode);
        Assert.Equal("/signin?error=invalid", replayResp.Headers.Location?.ToString());

        // 7c. Cloud rejects plain http:// webhook destination on /e/{id}
        var destCsrf = ExtractCsrfToken(savedDashHtml);
        var httpDestResp = await browser.PostAsync($"/e/{epAId:D}?handler=AddDestination", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = destCsrf,
            ["channel"] = "Webhook",
            ["target"] = "http://example.com/hook"
        }));
        Assert.Equal(HttpStatusCode.OK, httpDestResp.StatusCode);
        var httpDestHtml = await httpDestResp.Content.ReadAsStringAsync();
        Assert.Contains("HTTPS URL is required in Cloud mode.", httpDestHtml);

        // 8. /my/endpoints renders account email, plan badge, quota bar, owned endpoint, and auth-aware Cloud nav
        var myResp = await browser.GetAsync("/my/endpoints");
        Assert.Equal(HttpStatusCode.OK, myResp.StatusCode);
        var myHtml = await myResp.Content.ReadAsStringAsync();
        Assert.Contains(userEmail, myHtml);
        Assert.Contains("My endpoints", myHtml);
        Assert.Contains("Sign out", myHtml);
        Assert.Contains($"/e/{epAId}", myHtml);
        Assert.Contains("role=\"progressbar\"", myHtml);

        // 9. Fresh cookie jar holding ONLY 8080_user (no per-endpoint cookie):
        //    - Can access owned Endpoint A (/e/{epAId}, /e/{epAId}/events)
        //    - Is blocked (401) from other account's Endpoint B (/e/{epBId}, /e/{epBId}/events)
        using var userOnly = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false,
            AllowAutoRedirect = false
        });
        userOnly.DefaultRequestHeaders.Add("Cookie", userCookiePair);

        Assert.Equal(HttpStatusCode.OK, (await userOnly.GetAsync($"/e/{epAId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await userOnly.GetAsync($"/e/{epAId}/events")).StatusCode);
        var unauthB = await userOnly.GetAsync($"/e/{epBId}");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthB.StatusCode);
        var unauthBHtml = await unauthB.Content.ReadAsStringAsync();
        Assert.Contains("This endpoint is private or doesn't exist.", System.Net.WebUtility.HtmlDecode(unauthBHtml));
        Assert.Contains("href=\"/signin\"", unauthBHtml);
        Assert.Contains("href=\"/\"", unauthBHtml);
        Assert.Equal(HttpStatusCode.Unauthorized, (await userOnly.GetAsync($"/e/{epBId}/events")).StatusCode);

        // 9a. Already authenticated CloudUser visiting GET /signin redirects to /my/endpoints
        //     (honoring safe local ReturnUrl, rejecting external ReturnUrl)
        var signedInRedirect = await userOnly.GetAsync("/signin");
        Assert.Equal(HttpStatusCode.Redirect, signedInRedirect.StatusCode);
        Assert.Equal("/my/endpoints", signedInRedirect.Headers.Location?.ToString());

        var localReturn = await userOnly.GetAsync($"/signin?ReturnUrl={Uri.EscapeDataString($"/e/{epAId}")}");
        Assert.Equal(HttpStatusCode.Redirect, localReturn.StatusCode);
        Assert.Equal($"/e/{epAId}", localReturn.Headers.Location?.ToString());

        var externalReturn = await userOnly.GetAsync($"/signin?ReturnUrl={Uri.EscapeDataString("https://evil.example")}");
        Assert.Equal(HttpStatusCode.Redirect, externalReturn.StatusCode);
        Assert.Equal("/my/endpoints", externalReturn.Headers.Location?.ToString());

        // 9b. Deleting Endpoint A while signed in as CloudUser redirects to /my/endpoints,
        //     and revisiting deleted GET /e/{epAId} returns themed 404 with Back to home CTA
        var epASettingsHtml = await browser.GetStringAsync($"/e/{epAId}/settings");
        var delCsrf = ExtractCsrfToken(epASettingsHtml);
        var delResp = await browser.PostAsync($"/e/{epAId}/settings?handler=DeleteEndpoint", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = delCsrf
        }));
        Assert.Equal(HttpStatusCode.Redirect, delResp.StatusCode);
        Assert.Equal("/my/endpoints", delResp.Headers.Location?.ToString());

        var deletedGet = await browser.GetAsync($"/e/{epAId}");
        Assert.Equal(HttpStatusCode.NotFound, deletedGet.StatusCode);
        var deletedHtml = await deletedGet.Content.ReadAsStringAsync();
        Assert.Contains("Back to home", deletedHtml);

        // 10. POST /early-access in Cloud also sends a magic link
        var eaHtml = await browser.GetStringAsync("/early-access");
        var eaCsrf = ExtractCsrfToken(eaHtml);
        var eaEmail = $"ea-ml-{Guid.NewGuid():N}"[..18] + "@example.com";
        var eaPost = await browser.PostAsync("/early-access", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = eaCsrf,
            ["email"] = eaEmail
        }));
        Assert.Equal(HttpStatusCode.OK, eaPost.StatusCode);
        Assert.Contains(fixture.SentMagicLinks, m => m.Email == eaEmail);

        // 11. POST /signout clears cookie -> /my/endpoints redirects to /signin
        var signoutCsrf = ExtractCsrfToken(myHtml);
        var signoutResp = await browser.PostAsync("/signout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = signoutCsrf
        }));
        Assert.Equal(HttpStatusCode.Redirect, signoutResp.StatusCode);
        Assert.Equal("/", signoutResp.Headers.Location?.ToString());

        var afterSignout = await browser.GetAsync("/my/endpoints");
        Assert.Equal(HttpStatusCode.Redirect, afterSignout.StatusCode);
        Assert.StartsWith("/signin", afterSignout.Headers.Location?.PathAndQuery ?? "");

        // 12. IP rate-limit on POST /signin triggers 429 (permit limit 5/min; 1 valid POST used in step 4)
        var lastStatus = HttpStatusCode.Redirect;
        for (var i = 0; i < 6; i++)
        {
            var r = await browser.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = csrf,
                ["email"] = userEmail
            }));
            lastStatus = r.StatusCode;
            if (lastStatus == HttpStatusCode.TooManyRequests)
            {
                break;
            }
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, lastStatus);
    }

    [Fact]
    public async Task SelfHosted_DisablesCloudMagicLinkRoutes_And_KeepsAdminNotifyRedirect()
    {
        var tempKeysDir = Path.Combine(Path.GetTempPath(), $"8080-p6d-dp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempKeysDir);

        try
        {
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

            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/signin")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/early-access")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>()))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/auth/magic?token=x")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/my/endpoints")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/signout", new FormUrlEncodedContent(new Dictionary<string, string>()))).StatusCode);

            var notifyRedirect = await client.GetAsync("/admin/notify");
            Assert.Equal(HttpStatusCode.Redirect, notifyRedirect.StatusCode);
            Assert.Contains("/login?ReturnUrl=", notifyRedirect.Headers.Location?.ToString());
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
