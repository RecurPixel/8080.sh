using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eighty80.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class Phase3WebAndSseTests(PostgresFixture fixture)
{
    private async Task<(Guid Id, string IngestToken, string ManageToken, string FeedToken)> CreateEndpointAsync(HttpClient client)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/endpoints", new
        {
            slug = $"p3-{Guid.NewGuid():N}"[..14],
            preset = "stripe",
            ruleText = "type == invoice.payment_failed && data.object.amount_due >= 5000"
        });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return (
            json.GetProperty("id").GetGuid(),
            json.GetProperty("ingestToken").GetString()!,
            json.GetProperty("manageToken").GetString()!,
            json.GetProperty("feedToken").GetString()!
        );
    }

    private static string? ExtractAntiforgeryToken(string html)
    {
        var m = Regex.Match(html, """<meta name="csrf-token" content="([^"]+)"\s*/?>""");
        return m.Success ? m.Groups[1].Value : null;
    }

    [Fact]
    public async Task Landing_CspNonce_NoUnsafeInline_And_PlaygroundWorks()
    {
        using var client = fixture.Factory.CreateClient();

        var homeResp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, homeResp.StatusCode);
        Assert.True(homeResp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
        var csp = string.Join(" ", cspValues);
        Assert.Contains("'nonce-", csp);
        Assert.DoesNotContain("unsafe-inline", csp);

        var pgResp = await client.PostAsJsonAsync("/api/v1/playground/run", new
        {
            preset = "stripe",
            ruleText = "type == invoice.payment_failed && data.object.amount_due >= 5000",
            payloadJson = """{"type":"invoice.payment_failed","data":{"object":{"amount_due":14900,"customer_email":"a@b.com"}}}""",
            turnstileToken = ""
        });
        Assert.Equal(HttpStatusCode.OK, pgResp.StatusCode);
        var pg = await pgResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1.0, pg.GetProperty("score").GetDouble());
        Assert.Equal("forwarded", pg.GetProperty("route").GetString());
        Assert.DoesNotContain("a@b.com", pg.GetProperty("cleanedPayload").GetString());
    }

    [Fact]
    public async Task SessionCookieFlow_ProtectsPages_SseStreamsAndReplays_And_FeedEtag304()
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false
        });

        var (epId, ingestToken, manageToken, feedToken) = await CreateEndpointAsync(client);

        // Without cookie, all /e/{id}* pages return 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/e/{epId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/e/{epId}/events")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/e/{epId}/analytics")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/e/{epId}/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/e/{epId}/stream")).StatusCode);

        // Exchange manage token for HttpOnly session cookie
        var badEx = await client.PostAsJsonAsync($"/e/{epId}/session", new { token = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, badEx.StatusCode);

        var okEx = await client.PostAsJsonAsync($"/e/{epId}/session", new { token = manageToken });
        Assert.Equal(HttpStatusCode.OK, okEx.StatusCode);
        Assert.Contains(okEx.Headers.GetValues("Set-Cookie"), c => c.Contains($"ep_{epId:D}=") && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));

        // Authenticated pages return 200 OK with strict CSP nonce (zero unsafe-inline)
        var dashResp = await client.GetAsync($"/e/{epId}");
        Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
        var dashCsp = string.Join(" ", dashResp.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("'nonce-", dashCsp);
        Assert.DoesNotContain("unsafe-inline", dashCsp);
        Assert.Equal("no-referrer", dashResp.Headers.GetValues("Referrer-Policy").Single());
        var dashHtml = await dashResp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/e/{epId}/events")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/e/{epId}/analytics")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/e/{epId}/settings")).StatusCode);

        // Seed an event via ingest
        var ingestPayload = """{"id":"evt_p3_1","type":"invoice.payment_failed","data":{"object":{"amount_due":9900}}}""";
        var ingestResp = await client.PostAsync($"/in/{ingestToken}", new StringContent(ingestPayload, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, ingestResp.StatusCode);
        var firstEventId = (await ingestResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("eventId").GetGuid();

        // Insert a second matched event directly so SSE Last-Event-ID replay & JSON Feed are deterministic
        Guid secondEventId;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var ev = new WebhookEvent
            {
                EndpointId = epId,
                SourceLabel = "invoice.payment_failed",
                RuleVersion = 1,
                Score = 0.93f,
                Route = EventRoute.Forwarded,
                ReceivedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            secondEventId = ev.Id;
            db.Events.Add(ev);
            db.EventPayloads.Add(new EventPayload
            {
                EventId = ev.Id,
                ReceivedAt = ev.ReceivedAt,
                CleanedPayload = """{"type":"invoice.payment_failed","amount_due":9900}"""
            });
            await db.SaveChangesAsync();
        }

        // SSE stream returns text/event-stream, X-Accel-Buffering: no, initial ping, and replays missed event on Last-Event-ID
        using (var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var sseReq = new HttpRequestMessage(HttpMethod.Get, $"/e/{epId}/stream");
            sseReq.Headers.Add("Last-Event-ID", firstEventId.ToString("D"));
            using var sseResp = await client.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
            Assert.Equal(HttpStatusCode.OK, sseResp.StatusCode);
            Assert.Equal("text/event-stream", sseResp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("no", sseResp.Headers.GetValues("X-Accel-Buffering").Single());

            await using var stream = await sseResp.Content.ReadAsStreamAsync(sseCts.Token);
            using var reader = new StreamReader(stream);
            var sb = new StringBuilder();
            while (sb.Length < 400 && !sseCts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(sseCts.Token);
                if (line is null) break;
                sb.AppendLine(line);
                if (sb.ToString().Contains(secondEventId.ToString("D")))
                {
                    break;
                }
            }

            var sseBody = sb.ToString();
            Assert.Contains("event: ping", sseBody);
            Assert.Contains("event: event", sseBody);
            Assert.Contains(secondEventId.ToString("D"), sseBody);
        }

        // Wait briefly for background worker to score firstEventId so the feed ETag is stable
        var scoreDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < scoreDeadline)
        {
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var r = await db.Events.AsNoTracking().Where(e => e.Id == firstEventId).Select(e => e.Route).SingleAsync();
            if (r != EventRoute.Pending)
            {
                break;
            }

            await Task.Delay(50);
        }

        // JSON Feed 1.1 returns application/feed+json, _x8080, weak ETag, and 304 Not Modified on If-None-Match
        var feedResp = await client.GetAsync($"/feed/{feedToken}.json");
        Assert.Equal(HttpStatusCode.OK, feedResp.StatusCode);
        Assert.Equal("application/feed+json", feedResp.Content.Headers.ContentType?.MediaType);
        var etag = feedResp.Headers.ETag?.ToString();
        Assert.NotNull(etag);
        Assert.StartsWith("W/\"", etag);
        var feedJson = await feedResp.Content.ReadAsStringAsync();
        Assert.Contains("https://jsonfeed.org/version/1.1", feedJson);
        Assert.Contains("\"_x8080\"", feedJson);

        var feed304Req = new HttpRequestMessage(HttpMethod.Get, $"/feed/{feedToken}.json");
        feed304Req.Headers.Add("If-None-Match", etag);
        var feed304Resp = await client.SendAsync(feed304Req);
        Assert.Equal(HttpStatusCode.NotModified, feed304Resp.StatusCode);

        // Rule edit bumps active_rule_version to 2
        var csrf = ExtractAntiforgeryToken(dashHtml)!;
        var ruleForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrf,
            ["ruleText"] = "data.object.amount_due >= 10000",
            ["threshold"] = "0.85",
            ["reviewFloor"] = "0.40"
        });
        var ruleResp = await client.PostAsync($"/e/{epId}?handler=UpdateRule", ruleForm);
        Assert.Equal(HttpStatusCode.OK, ruleResp.StatusCode);

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var ep = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == epId);
            Assert.Equal(2, ep.ActiveRuleVersion);
        }

        // Event feedback persists to events.feedback and increments analytics_hourly.feedback_fn
        var fbReq = new HttpRequestMessage(HttpMethod.Post, $"/e/{epId}/events/{secondEventId}/feedback")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["feedback"] = "should_have_sent"
            })
        };
        fbReq.Headers.Add("RequestVerificationToken", csrf);
        var fbResp = await client.SendAsync(fbReq);
        Assert.Equal(HttpStatusCode.OK, fbResp.StatusCode);

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var ev = await db.Events.AsNoTracking().SingleAsync(e => e.Id == secondEventId);
            Assert.Equal("should_have_sent", ev.Feedback);
            var analyticsRows = await db.AnalyticsHourly.AsNoTracking().Where(a => a.EndpointId == epId).ToListAsync();
            Assert.True(analyticsRows.Sum(a => a.FeedbackFn) >= 1);
        }

        // Pause / Resume toggle
        var pauseReq = new HttpRequestMessage(HttpMethod.Post, $"/e/{epId}/settings?handler=TogglePause")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = csrf
            })
        };
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(pauseReq)).StatusCode);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(EndpointStatus.Paused, (await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == epId)).Status);
        }

        // Rotate ingest token -> old token returns 404
        var rotateReq = new HttpRequestMessage(HttpMethod.Post, $"/e/{epId}/settings?handler=RotateToken")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = csrf,
                ["tokenKind"] = "ingest"
            })
        };
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(rotateReq)).StatusCode);
        var oldIngestResp = await client.PostAsync($"/in/{ingestToken}", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, oldIngestResp.StatusCode);

        // Delete endpoint cascades cleanly
        var delReq = new HttpRequestMessage(HttpMethod.Post, $"/e/{epId}/settings?handler=DeleteEndpoint")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = csrf
            })
        };
        var delResp = await client.SendAsync(delReq);
        Assert.Equal(HttpStatusCode.Redirect, delResp.StatusCode);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Endpoints.AsNoTracking().AnyAsync(e => e.Id == epId));
        }
    }
}
