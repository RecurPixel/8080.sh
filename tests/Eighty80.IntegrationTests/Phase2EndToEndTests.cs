using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Outbox;
using Eighty80.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class Phase2EndToEndTests(PostgresFixture fixture)
{
    private sealed record ReceivedWebhook(
        string Path,
        string? Timestamp,
        string? Signature,
        string? DeliveryId,
        byte[] RawBody,
        int StatusReturned);

    private static string Sha256HexLower(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static string HmacHexLower(string secret, string signingString) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(signingString)));

    private static async Task<(WebApplication App, string BaseUrl, ConcurrentQueue<ReceivedWebhook> Received)> StartLocalWebhookServerAsync(
        Func<string, int, int> statusCodeSelector)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        var received = new ConcurrentQueue<ReceivedWebhook>();
        var counters = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        app.MapPost("/{**path}", async ctx =>
        {
            var path = "/" + (ctx.Request.RouteValues["path"]?.ToString() ?? string.Empty);
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            var raw = ms.ToArray();

            var attempt = counters.AddOrUpdate(path, 1, (_, prev) => prev + 1);
            var code = statusCodeSelector(path, attempt);

            received.Enqueue(new ReceivedWebhook(
                path,
                ctx.Request.Headers["X-Notify-Timestamp"].FirstOrDefault(),
                ctx.Request.Headers["X-Notify-Signature"].FirstOrDefault(),
                ctx.Request.Headers["X-Notify-Delivery-Id"].FirstOrDefault(),
                raw,
                code));

            ctx.Response.StatusCode = code;
            await ctx.Response.WriteAsync(code >= 200 && code < 300 ? "ok" : "err");
        });

        await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return (app, address, received);
    }

    [Fact]
    public async Task EndToEnd_StripeIngest_Score_Retry503To200_VerifySignatureAndStableDeliveryId()
    {
        var factory = fixture.Factory;
        using var client = factory.CreateClient();
        var secretProtector = factory.Services.GetRequiredService<ISecretProtector>();

        var (receiver, baseUrl, received) = await StartLocalWebhookServerAsync(
            (path, attempt) => path == "/hook-retry" && attempt == 1 ? 503 : 200);

        await using var _ = receiver;

        const string stripeSecret = "whsec_e2e_stripe_test_secret";
        const string webhookSigningSecret = "dest_notify_secret_xyz";
        var ingestToken = $"ing_{Guid.NewGuid():N}";
        var manageToken = $"mng_{Guid.NewGuid():N}";
        var feedToken = $"fed_{Guid.NewGuid():N}";

        var account = new Account { Email = $"e2e-{Guid.NewGuid():N}@example.com", MonthlyQuota = 100 };
        var endpoint = new Endpoint
        {
            AccountId = account.Id,
            Slug = $"e2e-{Guid.NewGuid():N}"[..16],
            IngestTokenHash = Sha256HexLower(ingestToken),
            ManageTokenHash = Sha256HexLower(manageToken),
            FeedTokenHash = Sha256HexLower(feedToken),
            SourcePreset = SourcePreset.Stripe,
            AiProvider = "rules",
            Threshold = 0.80f,
            ReviewFloor = 0.45f,
            ActiveRuleVersion = 1
        };
        endpoint.HmacSecretEnc = secretProtector.ProtectString(stripeSecret, "endpoints", endpoint.Id, "hmac_secret_enc");

        var rule = new EndpointRule
        {
            EndpointId = endpoint.Id,
            Version = 1,
            RuleText = "type == invoice.payment_failed && data.object.amount_due >= 5000",
            RuleMode = "deterministic_path"
        };

        var dest = new Destination
        {
            EndpointId = endpoint.Id,
            Channel = DestinationChannel.Webhook,
            Enabled = true
        };
        dest.ConfigJsonEnc = secretProtector.ProtectString(
            JsonSerializer.Serialize(new { url = $"{baseUrl}/hook-retry", signingSecret = webhookSigningSecret }),
            "destinations", dest.Id, "config_json_enc");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Accounts.Add(account);
            db.Endpoints.Add(endpoint);
            db.EndpointRules.Add(rule);
            db.Destinations.Add(dest);
            await db.SaveChangesAsync();
        }

        // Send valid Stripe-signed webhook
        var stripeBody = """{"id":"evt_e2e_001","type":"invoice.payment_failed","livemode":false,"data":{"object":{"id":"in_42","status":"open","amount_due":9900}}}""";
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var sig = HmacHexLower(stripeSecret, $"{ts}.{stripeBody}");

        var req = new HttpRequestMessage(HttpMethod.Post, $"/in/{ingestToken}")
        {
            Content = new StringContent(stripeBody, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("Stripe-Signature", $"t={ts},v1={sig}");

        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);

        var bodyJson = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var eventId = bodyJson.GetProperty("eventId").GetGuid();

        // Duplicate delivery with same Stripe event id returns 200 duplicate noop
        var dupReq = new HttpRequestMessage(HttpMethod.Post, $"/in/{ingestToken}")
        {
            Content = new StringContent(stripeBody, Encoding.UTF8, "application/json")
        };
        dupReq.Headers.Add("Stripe-Signature", $"t={ts},v1={sig}");
        var dupResp = await client.SendAsync(dupReq);
        Assert.Equal(HttpStatusCode.OK, dupResp.StatusCode);

        // Wait for background PostgresOutboxWorker to score -> 503 -> backoff (1s) -> 200
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (received.Count < 2 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        var calls = received.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(503, calls[0].StatusReturned);
        Assert.Equal(200, calls[1].StatusReturned);

        // Verify stable X-Notify-Delivery-Id across retries
        Assert.False(string.IsNullOrWhiteSpace(calls[0].DeliveryId));
        Assert.Equal(calls[0].DeliveryId, calls[1].DeliveryId);

        // Verify exact X-Notify-Signature: v1=<hex> over {ts}.{rawBody}
        foreach (var call in calls)
        {
            Assert.NotNull(call.Timestamp);
            Assert.NotNull(call.Signature);
            Assert.StartsWith("v1=", call.Signature);
            var expected = "v1=" + HmacHexLower(webhookSigningSecret, $"{call.Timestamp}.{Encoding.UTF8.GetString(call.RawBody)}");
            Assert.Equal(expected, call.Signature);
        }

        // Event updated to forwarded and deliver_notification job marked done
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var ev = await db.Events.AsNoTracking().SingleAsync(e => e.Id == eventId);
            Assert.Equal(EventRoute.Forwarded, ev.Route);
            Assert.Equal(1.0f, ev.Score);

            var deliverJob = await db.OutboxJobs.AsNoTracking()
                .SingleAsync(j => j.EventId == eventId && j.JobType == OutboxJobType.DeliverNotification);
            Assert.Equal(OutboxStatus.Done, deliverJob.Status);
            Assert.Equal(2, deliverJob.Attempts);
        }
    }

    [Fact]
    public async Task Terminal404FiveTimes_AutoPausesDestination_And_TestEndpointDelivers()
    {
        var factory = fixture.Factory;
        using var client = factory.CreateClient();
        var secretProtector = factory.Services.GetRequiredService<ISecretProtector>();
        var enqueuer = factory.Services.GetRequiredService<IOutboxEnqueuer>();

        var (receiver, baseUrl, received) = await StartLocalWebhookServerAsync(
            (path, _) => path == "/hook-404" ? 404 : 200);
        await using var _ = receiver;

        var manageToken = $"mng_{Guid.NewGuid():N}";
        var endpoint = new Endpoint
        {
            Slug = $"ap-{Guid.NewGuid():N}"[..16],
            IngestTokenHash = Sha256HexLower($"ing_{Guid.NewGuid():N}"),
            ManageTokenHash = Sha256HexLower(manageToken),
            FeedTokenHash = Sha256HexLower($"fed_{Guid.NewGuid():N}"),
            SourcePreset = SourcePreset.Generic,
            AiProvider = "rules",
            ActiveRuleVersion = 1
        };

        var dest404 = new Destination
        {
            EndpointId = endpoint.Id,
            Channel = DestinationChannel.Webhook,
            Enabled = true
        };
        dest404.ConfigJsonEnc = secretProtector.ProtectString(
            JsonSerializer.Serialize(new { url = $"{baseUrl}/hook-404", signingSecret = "sec404" }),
            "destinations", dest404.Id, "config_json_enc");

        var destOk = new Destination
        {
            EndpointId = endpoint.Id,
            Channel = DestinationChannel.Webhook,
            Enabled = true
        };
        destOk.ConfigJsonEnc = secretProtector.ProtectString(
            JsonSerializer.Serialize(new { url = $"{baseUrl}/hook-ok", signingSecret = "secok" }),
            "destinations", destOk.Id, "config_json_enc");

        var events = Enumerable.Range(0, 5).Select(i => new WebhookEvent
        {
            EndpointId = endpoint.Id,
            SourceLabel = $"err.{i}",
            RuleVersion = 1,
            Score = 0.95f,
            Route = EventRoute.Forwarded
        }).ToList();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Endpoints.Add(endpoint);
            db.Destinations.AddRange(dest404, destOk);
            db.Events.AddRange(events);
            await db.SaveChangesAsync();
        }

        // Enqueue 5 deliveries to the 404 destination
        foreach (var ev in events)
        {
            await enqueuer.EnqueueDeliveryAsync(endpoint.Id, ev.Id, dest404.Id);
        }

        // Wait until destination is auto-paused
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        Destination? refreshed = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            refreshed = await db.Destinations.AsNoTracking().SingleAsync(d => d.Id == dest404.Id);
            if (!refreshed.Enabled)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(refreshed);
        Assert.False(refreshed.Enabled);
        Assert.Equal(5, refreshed.ConsecutiveFailures);
        Assert.NotNull(refreshed.DisabledAt);
        Assert.NotNull(refreshed.DisabledReason);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var jobs = await db.OutboxJobs.AsNoTracking()
                .Where(j => j.DestinationId == dest404.Id)
                .ToListAsync();
            Assert.Equal(5, jobs.Count);
            Assert.All(jobs, j =>
            {
                Assert.Equal(OutboxStatus.Dlq, j.Status);
                Assert.Equal(1, j.Attempts);
            });
        }

        // Synchronous test alert hits destOk and returns 200 success (authorized with X-Manage-Token)
        var testReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/endpoints/{endpoint.Id}/destinations/test")
        {
            Content = JsonContent.Create(new { destinationId = destOk.Id })
        };
        testReq.Headers.Add("X-Manage-Token", manageToken);
        var testResp = await client.SendAsync(testReq);
        Assert.Equal(HttpStatusCode.OK, testResp.StatusCode);
        var testJson = await testResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(testJson.GetProperty("success").GetBoolean());
        Assert.Contains(received, r => r.Path == "/hook-ok" && r.StatusReturned == 200);
    }

    [Fact]
    public async Task ConcurrentSkipLockedWorkers_ClaimZeroDuplicates_And_AnalyticsBatchFlushMatchesExactly()
    {
        var factory = fixture.Factory;
        var analytics = factory.Services.GetRequiredService<IAnalyticsCollector>();

        var endpoint = new Endpoint
        {
            Slug = $"sl-{Guid.NewGuid():N}"[..16],
            IngestTokenHash = Sha256HexLower($"ing_{Guid.NewGuid():N}"),
            ManageTokenHash = Sha256HexLower($"mng_{Guid.NewGuid():N}"),
            FeedTokenHash = Sha256HexLower($"fed_{Guid.NewGuid():N}"),
            SourcePreset = SourcePreset.Generic,
            AiProvider = "rules",
            ActiveRuleVersion = 1
        };

        // Run the 5-worker SKIP LOCKED claim test against an isolated PostgreSQL 17 database
        // (no background PostgresOutboxWorker running against it) so assertions are deterministic.
        var isolatedDbName = $"eighty80_sl_{Guid.NewGuid():N}"[..24];
        var adminConnBuilder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        var isolatedConnBuilder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Database = isolatedDbName
        };
        var isolatedConnString = isolatedConnBuilder.ConnectionString;

        await using (var adminConn = new NpgsqlConnection(adminConnBuilder.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{isolatedDbName}\";", adminConn);
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var isolatedServices = new ServiceCollection();
            isolatedServices.AddDbContext<AppDbContext>(opt => opt.UseNpgsql(isolatedConnString));
            await using var isolatedProvider = isolatedServices.BuildServiceProvider();

            var jobIds = new List<Guid>(25);
            await using (var scope = isolatedProvider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();

                db.Endpoints.Add(new Endpoint
                {
                    Id = endpoint.Id,
                    Slug = endpoint.Slug,
                    IngestTokenHash = endpoint.IngestTokenHash,
                    ManageTokenHash = endpoint.ManageTokenHash,
                    FeedTokenHash = endpoint.FeedTokenHash,
                    SourcePreset = endpoint.SourcePreset,
                    AiProvider = endpoint.AiProvider,
                    ActiveRuleVersion = endpoint.ActiveRuleVersion
                });

                for (var i = 0; i < 25; i++)
                {
                    var id = Guid.CreateVersion7();
                    jobIds.Add(id);
                    db.OutboxJobs.Add(new OutboxJob
                    {
                        Id = id,
                        DeliveryId = Guid.CreateVersion7(),
                        JobType = OutboxJobType.PaddleSync,
                        EndpointId = endpoint.Id,
                        Status = OutboxStatus.Queued,
                        NextRunAt = DateTimeOffset.UtcNow.AddMinutes(-5)
                    });
                }

                await db.SaveChangesAsync();
            }

            var isolatedScopeFactory = isolatedProvider.GetRequiredService<IServiceScopeFactory>();
            var isolatedWorker = ActivatorUtilities.CreateInstance<PostgresOutboxWorker>(
                factory.Services,
                isolatedScopeFactory);

            var claimTasks = Enumerable.Range(0, 5)
                .Select(_ => isolatedWorker.ClaimBatchAsync(5))
                .ToArray();
            var results = await Task.WhenAll(claimTasks);

            var claimed = results.SelectMany(x => x).ToList();
            var claimedIds = claimed.Select(x => x.Id).ToList();

            Assert.Equal(25, claimedIds.Count);
            Assert.Equal(25, claimedIds.Distinct().Count());
            Assert.True(claimedIds.ToHashSet().SetEquals(jobIds));
        }
        finally
        {
            NpgsqlConnection.ClearPool(new NpgsqlConnection(isolatedConnString));
            await using var adminConn = new NpgsqlConnection(adminConnBuilder.ConnectionString);
            await adminConn.OpenAsync();
            await using var dropCmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{isolatedDbName}\" WITH (FORCE);", adminConn);
            await dropCmd.ExecuteNonQueryAsync();
        }

        // Analytics batch flush math verification on primary DB
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Endpoints.Add(endpoint);
            await db.SaveChangesAsync();
        }

        var hour = new DateTimeOffset(2026, 12, 28, 3, 0, 0, TimeSpan.Zero);
        analytics.Record(new AnalyticsSample(endpoint.Id, hour.AddMinutes(1), EventRoute.Forwarded, 0.91f, 40));
        analytics.Record(new AnalyticsSample(endpoint.Id, hour.AddMinutes(2), EventRoute.Review, 0.55f, 60));
        analytics.Record(new AnalyticsSample(endpoint.Id, hour.AddMinutes(3), EventRoute.Quarantined, 0.05f, 25));
        analytics.Record(new AnalyticsSample(endpoint.Id, hour.AddMinutes(4), EventRoute.Forwarded, 1.00f, 15));
        analytics.RecordDeliveryFailure(endpoint.Id, hour.AddMinutes(5));

        await analytics.FlushAsync();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.AnalyticsHourly.AsNoTracking()
                .SingleAsync(a => a.EndpointId == endpoint.Id && a.BucketHour == hour);

            Assert.Equal(4, row.TotalIn);
            Assert.Equal(2, row.ForwardedCnt);
            Assert.Equal(1, row.ReviewCnt);
            Assert.Equal(1, row.QuarantinedCnt);
            Assert.Equal(1, row.FailedDeliveries);
            Assert.Equal(4, row.ScoredCnt);
            Assert.Equal(140L, row.DecisionMsSum);
            // Buckets: 0.05->[0], 0.55->[5], 0.91->[9], 1.00->[9] (clamped)
            Assert.Equal(new[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 2 }, row.ScoreBuckets);
        }
    }
}
