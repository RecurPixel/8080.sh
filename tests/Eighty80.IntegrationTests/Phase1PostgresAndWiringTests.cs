using System.Net;
using System.Security.Cryptography;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DependencyInjection;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using RecurPixel.Notify;
using RecurPixel.Notify.Channels;

namespace Eighty80.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class Phase1PostgresAndWiringTests(PostgresFixture fixture)
{
    private static string RandomHash64()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    [Fact]
    public async Task MigrationsSchemaPartitionsAndPartialIndexes_WorkOnPostgres17()
    {
        var factory = fixture.Factory;
        // Trigger startup (migrations + startup partition maintenance)
        using var client = factory.CreateClient();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // 1. Model matches migrations cleanly
        Assert.False(db.Database.HasPendingModelChanges());

        // 2. All 12 expected tables exist
        var tableNames = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT tablename AS "Value"
                FROM pg_tables
                WHERE schemaname = 'public'
                """)
            .ToListAsync();

        string[] requiredTables =
        [
            "accounts",
            "account_usage_monthly",
            "paddle_webhook_events",
            "endpoints",
            "endpoint_rules",
            "destinations",
            "events",
            "event_payloads",
            "outbox_jobs",
            "analytics_hourly",
            "DataProtectionKeys",
            "NotificationLogs"
        ];
        foreach (var table in requiredTables)
        {
            Assert.Contains(table, tableNames);
        }

        // 3. event_payloads is a partitioned table (relkind = 'p')
        var relKind = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT relkind::text AS "Value"
                FROM pg_class
                WHERE relname = 'event_payloads'
                """)
            .SingleAsync();
        Assert.Equal("p", relKind);

        // 4. events storage parameters (fillfactor=80, autovacuum_vacuum_scale_factor=0.01)
        var relOptions = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT array_to_string(reloptions, ',') AS "Value"
                FROM pg_class
                WHERE relname = 'events'
                """)
            .SingleAsync();
        Assert.Contains("fillfactor=80", relOptions);
        Assert.Contains("autovacuum_vacuum_scale_factor=0.01", relOptions);

        // 5. DailyPartitionManager creates today..today+3d idempotently, inserts payload, drops expired partition
        var partitionManager = factory.Services.GetRequiredService<DailyPartitionManager>();
        var todayUtc = DateOnly.FromDateTime(DateTime.UtcNow);
        var ensured = await partitionManager.EnsurePartitionsAsync(todayUtc, daysAhead: 3);
        Assert.Equal(4, ensured.Count);

        var secondRun = await partitionManager.EnsurePartitionsAsync(todayUtc, daysAhead: 3);
        Assert.Equal(ensured, secondRun);

        // Insert into today's partition via EF Core
        var nowUtc = new DateTimeOffset(DateTime.UtcNow, TimeSpan.Zero);
        var payloadEventId = Guid.CreateVersion7();
        db.EventPayloads.Add(new EventPayload
        {
            EventId = payloadEventId,
            ReceivedAt = nowUtc,
            CleanedPayload = """{"ok":true}"""
        });
        await db.SaveChangesAsync();

        // Create an expired partition (10 days ago), insert into it, then drop via DropExpiredPartitionsAsync
        var expiredDay = todayUtc.AddDays(-10);
        var expiredName = DailyPartitionManager.FormatPartitionName(expiredDay);
        var expiredNext = expiredDay.AddDays(1);
        var createExpiredSql =
            $"CREATE TABLE IF NOT EXISTS {expiredName} PARTITION OF event_payloads " +
            $"FOR VALUES FROM ('{expiredDay:yyyy-MM-dd}T00:00:00Z') TO ('{expiredNext:yyyy-MM-dd}T00:00:00Z');";
        await db.Database.ExecuteSqlRawAsync(createExpiredSql);

        var expiredEventId = Guid.CreateVersion7();
        var expiredTimestamp = new DateTimeOffset(expiredDay.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc), TimeSpan.Zero);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO event_payloads (event_id, received_at, cleaned_payload) VALUES ({expiredEventId}, {expiredTimestamp}, '{{}}'::jsonb);");

        var dropped = await partitionManager.DropExpiredPartitionsAsync(todayUtc, retentionDays: 2);
        Assert.Contains(expiredName, dropped);

        // Today's row is still intact
        var remaining = await db.EventPayloads.AsNoTracking()
            .SingleAsync(x => x.EventId == payloadEventId);
        Assert.Contains("ok", remaining.CleanedPayload);

        // 6. ux_accounts_email_lower enforces case-insensitive uniqueness
        var emailTag = Guid.NewGuid().ToString("N")[..8];
        db.Accounts.Add(new Account { Email = $"User-{emailTag}@Example.COM" });
        await db.SaveChangesAsync();

        db.Accounts.Add(new Account { Email = $"user-{emailTag}@example.com" });
        var emailEx = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("23505", Assert.IsType<PostgresException>(emailEx.InnerException).SqlState);
        db.ChangeTracker.Clear();

        // 7. Partial unique indexes: ux_events_idem, ux_outbox_score, ux_outbox_deliver
        var endpoint = new Endpoint
        {
            Slug = $"ep-{emailTag}",
            IngestTokenHash = RandomHash64(),
            ManageTokenHash = RandomHash64(),
            FeedTokenHash = RandomHash64()
        };
        var dest1 = new Destination
        {
            EndpointId = endpoint.Id,
            Channel = DestinationChannel.Webhook,
            ConfigJsonEnc = [1, 2, 3]
        };
        var dest2 = new Destination
        {
            EndpointId = endpoint.Id,
            Channel = DestinationChannel.Slack,
            ConfigJsonEnc = [4, 5, 6]
        };
        db.Endpoints.Add(endpoint);
        db.Destinations.AddRange(dest1, dest2);
        await db.SaveChangesAsync();

        // Multiple NULL and empty idempotency_key rows allowed
        var evNull1 = new WebhookEvent { EndpointId = endpoint.Id, SourceLabel = "generic", RuleVersion = 1, IdempotencyKey = null };
        var evNull2 = new WebhookEvent { EndpointId = endpoint.Id, SourceLabel = "generic", RuleVersion = 1, IdempotencyKey = null };
        var evEmpty1 = new WebhookEvent { EndpointId = endpoint.Id, SourceLabel = "generic", RuleVersion = 1, IdempotencyKey = "" };
        var evEmpty2 = new WebhookEvent { EndpointId = endpoint.Id, SourceLabel = "generic", RuleVersion = 1, IdempotencyKey = "" };
        var evKey1 = new WebhookEvent { EndpointId = endpoint.Id, SourceLabel = "stripe", RuleVersion = 1, IdempotencyKey = "evt_123" };
        db.Events.AddRange(evNull1, evNull2, evEmpty1, evEmpty2, evKey1);
        await db.SaveChangesAsync();

        // Duplicate non-empty idempotency_key rejected
        db.Events.Add(new WebhookEvent { EndpointId = endpoint.Id, SourceLabel = "stripe", RuleVersion = 1, IdempotencyKey = "evt_123" });
        var idemEx = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("23505", Assert.IsType<PostgresException>(idemEx.InnerException).SqlState);
        db.ChangeTracker.Clear();

        // ux_outbox_score: one score_event per event_id
        db.OutboxJobs.Add(new OutboxJob
        {
            JobType = OutboxJobType.ScoreEvent,
            EndpointId = endpoint.Id,
            EventId = evKey1.Id
        });
        await db.SaveChangesAsync();

        db.OutboxJobs.Add(new OutboxJob
        {
            JobType = OutboxJobType.ScoreEvent,
            EndpointId = endpoint.Id,
            EventId = evKey1.Id
        });
        var scoreEx = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("23505", Assert.IsType<PostgresException>(scoreEx.InnerException).SqlState);
        db.ChangeTracker.Clear();

        // ux_outbox_deliver: one deliver_notification per (event_id, destination_id)
        db.OutboxJobs.AddRange(
            new OutboxJob { JobType = OutboxJobType.DeliverNotification, EndpointId = endpoint.Id, EventId = evKey1.Id, DestinationId = dest1.Id },
            new OutboxJob { JobType = OutboxJobType.DeliverNotification, EndpointId = endpoint.Id, EventId = evKey1.Id, DestinationId = dest2.Id });
        await db.SaveChangesAsync();

        db.OutboxJobs.Add(new OutboxJob
        {
            JobType = OutboxJobType.DeliverNotification,
            EndpointId = endpoint.Id,
            EventId = evKey1.Id,
            DestinationId = dest1.Id
        });
        var deliverEx = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("23505", Assert.IsType<PostgresException>(deliverEx.InnerException).SqlState);
        db.ChangeTracker.Clear();

        // 8. CHECK constraints on endpoints (threshold / review_floor) and events (score)
        db.Endpoints.Add(new Endpoint
        {
            Slug = $"bad-thresh-{emailTag}",
            IngestTokenHash = RandomHash64(),
            ManageTokenHash = RandomHash64(),
            FeedTokenHash = RandomHash64(),
            Threshold = 0.50f,
            ReviewFloor = 0.50f
        });
        var ckEx = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("23514", Assert.IsType<PostgresException>(ckEx.InnerException).SqlState);
        db.ChangeTracker.Clear();

        db.Events.Add(new WebhookEvent { EndpointId = endpoint.Id, SourceLabel = "generic", RuleVersion = 1, Score = 1.5f });
        var scoreCkEx = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("23514", Assert.IsType<PostgresException>(scoreCkEx.InnerException).SqlState);
    }

    [Fact]
    public async Task WebHost_HealthEndpointsNotifyChannelsAndHardeningDefaults_Work()
    {
        var factory = fixture.Factory;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        // /healthz and /readyz return 200 OK
        var healthz = await client.GetAsync("/healthz");
        var readyz = await client.GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.OK, healthz.StatusCode);
        Assert.Equal(HttpStatusCode.OK, readyz.StatusCode);

        // /admin/notify is disabled (404) in Cloud and role-gated in SelfHosted (must not be 200 OK)
        var adminNotify = await client.GetAsync("/admin/notify");
        Assert.NotEqual(HttpStatusCode.OK, adminNotify.StatusCode);
        HttpStatusCode[] expectedAuthStatuses =
        [
            HttpStatusCode.NotFound,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Redirect,
            HttpStatusCode.Forbidden
        ];
        Assert.Contains(adminNotify.StatusCode, expectedAuthStatuses);

        // HostOptions.ShutdownTimeout == 20s and RateLimiter RejectionStatusCode == 429
        var hostOptions = factory.Services.GetRequiredService<IOptions<HostOptions>>().Value;
        Assert.Equal(TimeSpan.FromSeconds(20), hostOptions.ShutdownTimeout);

        var rateLimiterOptions = factory.Services.GetRequiredService<IOptions<RateLimiterOptions>>().Value;
        Assert.Equal(429, rateLimiterOptions.RejectionStatusCode);

        // All 9 RecurPixel.Notify v0.4.0 dynamic channels resolve via keyed DI ("{channel}:default") with zero static credentials
        string[] expectedChannels =
        [
            "webhook", "slack", "discord", "teams", "telegram",
            "googlechat", "pagerduty", "ntfy", "pushover"
        ];
        Assert.Equal(9, expectedChannels.Length);
        foreach (var expected in expectedChannels)
        {
            var channel = factory.Services.GetRequiredKeyedService<INotificationChannel>($"{expected}:default");
            Assert.IsAssignableFrom<IDynamicNotificationChannel>(channel);
            Assert.Equal(expected, channel.ChannelName, ignoreCase: true);
        }

        // DataProtection round-trips and persists an encrypted key into DataProtectionKeys (Cloud mode)
        var dpProvider = factory.Services.GetRequiredService<IDataProtectionProvider>();
        var protector = dpProvider.CreateProtector("eighty80-phase1-smoke");
        var protectedToken = protector.Protect("hello-8080");
        Assert.Equal("hello-8080", protector.Unprotect(protectedToken));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var dpKeys = await db.DataProtectionKeys.AsNoTracking().ToListAsync();
        Assert.NotEmpty(dpKeys);
        Assert.Contains(dpKeys, k => k.Xml is not null && k.Xml.Contains("encryptedKey", StringComparison.Ordinal));

        Assert.NotNull(factory.Services.GetRequiredService<INotifyService>());
        Assert.NotNull(factory.Services.GetRequiredService<INotificationLogStore>());
        Assert.NotNull(factory.Services.GetRequiredService<ISecretProtector>());
    }
}
