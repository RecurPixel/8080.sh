using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Eighty80.Application.Options;
using Eighty80.Infrastructure.Security;
using Eighty80.Web.Pages;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Eighty80.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class Phase6gSeoTests(PostgresFixture fixture)
{
    [Fact]
    public async Task SeoAssets_MetaTags_JsonLd_NoIndex_Robots_And_Sitemap_Work()
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        // 1. Favicons, manifest & 1200x630 OG PNG
        foreach (var path in new[]
                 {
                     "/favicon.svg",
                     "/favicon.ico",
                     "/apple-touch-icon.png",
                     "/icon-512.png",
                     "/site.webmanifest",
                     "/og-image.png"
                 })
        {
            var resp = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var ogBytes = await client.GetByteArrayAsync("/og-image.png");
        Assert.True(ogBytes.Length < 81_920, $"og-image.png too large: {ogBytes.Length} bytes");
        // Verify PNG magic + IHDR width/height (bytes 16..24 big-endian)
        Assert.Equal(0x89, ogBytes[0]);
        Assert.Equal((byte)'P', ogBytes[1]);
        Assert.Equal((byte)'N', ogBytes[2]);
        Assert.Equal((byte)'G', ogBytes[3]);
        var width = BinaryPrimitives.ReadInt32BigEndian(ogBytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(ogBytes.AsSpan(20, 4));
        Assert.Equal(1200, width);
        Assert.Equal(630, height);

        // 2. Landing (/) renders absolute og:image, twitter card, canonical, favicons & CSP-nonce JSON-LD
        var homeResp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, homeResp.StatusCode);
        var csp = string.Join(" ", homeResp.Headers.GetValues("Content-Security-Policy"));
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.OrdinalIgnoreCase);
        var nonceMatch = Regex.Match(csp, @"'nonce-([^']+)'");
        Assert.True(nonceMatch.Success, "Missing CSP nonce on /.");
        var nonce = nonceMatch.Groups[1].Value;

        var homeHtml = await homeResp.Content.ReadAsStringAsync();
        Assert.Contains("<link rel=\"canonical\" href=\"http://localhost/\"", homeHtml);
        Assert.Contains("<meta name=\"description\" content=\"", homeHtml);
        Assert.Contains("<meta property=\"og:image\" content=\"http://localhost/og-image.png\"", homeHtml);
        Assert.Contains("<meta property=\"og:image:width\" content=\"1200\"", homeHtml);
        Assert.Contains("<meta property=\"og:image:height\" content=\"630\"", homeHtml);
        Assert.Contains("<meta name=\"twitter:card\" content=\"summary_large_image\"", homeHtml);
        Assert.Contains("<link rel=\"icon\" href=\"/favicon.svg\"", homeHtml);
        Assert.Contains("<link rel=\"icon\" href=\"/favicon.ico\"", homeHtml);
        Assert.Contains("<link rel=\"apple-touch-icon\" href=\"/apple-touch-icon.png\"", homeHtml);
        Assert.Contains("<link rel=\"manifest\" href=\"/site.webmanifest\"", homeHtml);
        Assert.Contains($"<script type=\"application/ld+json\" nonce=\"{nonce}\">", WebUtility.HtmlDecode(homeHtml));
        Assert.Contains("\"@type\":\"SoftwareApplication\"", homeHtml);
        Assert.DoesNotContain("noindex", homeHtml);
        // Cloud mode Pro CTA points to local /signin
        Assert.Contains("href=\"/signin\"", homeHtml);

        // 3. Private & auth routes emit noindex, nofollow (and no canonical)
        var signinHtml = await client.GetStringAsync("/signin");
        Assert.Contains("<meta name=\"robots\" content=\"noindex, nofollow\" />", signinHtml);
        Assert.DoesNotContain("<link rel=\"canonical\"", signinHtml);

        var createResp = await client.PostAsJsonAsync("/api/v1/endpoints", new
        {
            slug = $"seo-{Guid.NewGuid():N}"[..12],
            preset = "stripe",
            ruleText = "Did a payment fail?"
        });
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var epId = created.GetProperty("id").GetGuid();
        var mng = created.GetProperty("manageToken").GetString()!;

        // Unauthenticated /e/{id} (_InvalidManageLink) returns 401 and also emits noindex
        var unauthEpResp = await client.GetAsync($"/e/{epId}");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthEpResp.StatusCode);
        var unauthEpHtml = await unauthEpResp.Content.ReadAsStringAsync();
        Assert.Contains("<meta name=\"robots\" content=\"noindex, nofollow\" />", unauthEpHtml);

        // Authenticated /e/{id} emits noindex and no canonical
        await client.PostAsJsonAsync($"/e/{epId}/session", new { token = mng });
        var authEpHtml = await client.GetStringAsync($"/e/{epId}");
        Assert.Contains("<meta name=\"robots\" content=\"noindex, nofollow\" />", authEpHtml);
        Assert.DoesNotContain("<link rel=\"canonical\"", authEpHtml);

        // 4. robots.txt
        var robotsResp = await client.GetAsync("/robots.txt");
        Assert.Equal(HttpStatusCode.OK, robotsResp.StatusCode);
        Assert.StartsWith("text/plain", robotsResp.Content.Headers.ContentType?.MediaType);
        var robotsText = await robotsResp.Content.ReadAsStringAsync();
        Assert.Contains("Disallow: /e/", robotsText);
        Assert.Contains("Disallow: /feed/", robotsText);
        Assert.Contains("Disallow: /in/", robotsText);
        Assert.Contains("Disallow: /ops/", robotsText);
        Assert.Contains("Sitemap: http://localhost/sitemap.xml", robotsText);

        // 5. sitemap.xml
        var sitemapResp = await client.GetAsync("/sitemap.xml");
        Assert.Equal(HttpStatusCode.OK, sitemapResp.StatusCode);
        Assert.Equal("application/xml", sitemapResp.Content.Headers.ContentType?.MediaType);
        var sitemapXml = await sitemapResp.Content.ReadAsStringAsync();
        var doc = XDocument.Parse(sitemapXml);
        XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
        var locs = doc.Descendants(ns + "loc").Select(e => e.Value).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("http://localhost/", locs);
        Assert.Contains("http://localhost/use-cases", locs);
        Assert.Contains("http://localhost/docs", locs);
        Assert.Contains("http://localhost/docs/stripe", locs);
        Assert.Contains("http://localhost/docs/self-hosting", locs);
        Assert.Contains("http://localhost/status", locs);
        Assert.Contains("http://localhost/privacy", locs);
        Assert.Contains("http://localhost/terms", locs);
        foreach (var src in DocsModel.Sources)
        {
            Assert.Contains($"http://localhost/docs/{src.Key}", locs);
        }
    }

    [Fact]
    public async Task SelfHosted_LandingProCta_LinksToHostedSignin_NotLocal404()
    {
        var tempKeysDir = Path.Combine(Path.GetTempPath(), $"8080-p6g-dp-{Guid.NewGuid():N}");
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

            using var client = selfFactory.CreateClient();
            var html = await client.GetStringAsync("/");
            Assert.Contains("href=\"https://8080.sh/signin\"", html);
            Assert.DoesNotContain("href=\"/signin\"", html);
        }
        finally
        {
            if (Directory.Exists(tempKeysDir))
            {
                Directory.Delete(tempKeysDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ErrorPages_RenderThemedHtml_WithExactStatusCodes_And_NeverRewriteApi()
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        // 1. Unknown browser GET route -> 404 with themed HTML, exact message, noindex & CSP nonce
        var missingResp = await client.GetAsync("/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
        var missingHtml = await missingResp.Content.ReadAsStringAsync();
        Assert.Contains("Nothing listening on this route.", missingHtml);
        Assert.Contains("GET /does-not-exist", missingHtml);
        Assert.Contains("<meta name=\"robots\" content=\"noindex, nofollow\" />", missingHtml);
        Assert.Contains("<header", missingHtml);
        Assert.Contains("<footer", missingHtml);
        var csp = string.Join(" ", missingResp.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("'nonce-", csp);
        Assert.DoesNotContain("unsafe-inline", csp);

        // 2. Unconfigured Cloud /ops -> 404 with themed HTML
        var opsResp = await client.GetAsync("/ops");
        Assert.Equal(HttpStatusCode.NotFound, opsResp.StatusCode);
        Assert.Contains("Nothing listening on this route.", await opsResp.Content.ReadAsStringAsync());

        // 3. Direct error views for 500, 403, 410, 429
        var expected = new[]
        {
            (500, "Our wire crossed—not yours."),
            (403, "Wrong badge for this door."),
            (410, "This 24h sandbox already packed up."),
            (429, "Easy there—burst limiter tripped.")
        };
        foreach (var (code, heading) in expected)
        {
            var r = await client.GetAsync($"/error/{code}");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Contains(heading, WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync()));
        }

        // 4. API / ingest POST routes stay JSON (never rewritten to HTML)
        var apiResp = await client.PostAsync("/in/unknown_token_xyz", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, apiResp.StatusCode);
        Assert.Equal("application/json", apiResp.Content.Headers.ContentType?.MediaType);
    }
}
