using System.Collections.Concurrent;
using System.Security.Cryptography;
using Eighty80.Application.Options;
using Eighty80.Infrastructure.Outbox;
using Eighty80.Infrastructure.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RecurPixel.Notify;
using RecurPixel.Notify.Channels;
using RecurPixel.Notify.Configuration;
using Testcontainers.PostgreSql;

namespace Eighty80.IntegrationTests;

public sealed class PostgresFixture : IAsyncLifetime
{
    public PostgreSqlContainer Container { get; } = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("eighty80_test")
        .WithUsername("eighty80")
        .WithPassword("eighty80_test_pw")
        .Build();

    public const string PaddleWebhookSecret = "pdl_ntfset_phase4_test_secret";

    public string ConnectionString => Container.GetConnectionString();

    public string MasterKeyBase64 { get; } = GenerateMasterKey();

    public ConcurrentQueue<(string Email, string Url)> SentMagicLinks { get; } = new();

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Container.StartAsync();

        Factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:Default", ConnectionString);
                builder.UseSetting(EditionOptions.EnvironmentVariable, "Cloud");
                builder.UseSetting(SecretProtectorOptions.MasterKeyEnvVar, MasterKeyBase64);
                builder.UseSetting("EIGHTY80_AUTO_MIGRATE", "true");
                builder.UseSetting("EIGHTY80_PAYLOAD_RETENTION_DAYS", "2");
                builder.UseSetting("EIGHTY80_PADDLE_WEBHOOK_SECRET", PaddleWebhookSecret);
                builder.UseSetting("EIGHTY80_PADDLE_PRO_PRICE_IDS", "pri_pro_monthly");
                builder.UseSetting("EIGHTY80_PADDLE_TEAM_PRICE_IDS", "pri_team_monthly");
                builder.UseSetting("EIGHTY80_ANON_ENDPOINT_HOURLY_LIMIT", "1000");

                // Test-only overrides so Notify Webhook channel can target local Kestrel (127.0.0.1 HTTP)
                builder.ConfigureTestServices(services =>
                {
                    var toRemove = services
                        .Where(d =>
                            (d.IsKeyedService && d.ServiceKey as string == "webhook:default" && d.ServiceType == typeof(INotificationChannel)) ||
                            d.ServiceType == typeof(IConfigureOptions<WebhookOptions>))
                        .ToList();
                    foreach (var d in toRemove)
                    {
                        services.Remove(d);
                    }

                    services.AddWebhookChannel(new WebhookOptions
                    {
                        AllowDynamicOverrides = true,
                        AllowPrivateNetworks = true,
                        AllowHttp = true
                    });
                    services.PostConfigure<OutboxWorkerOptions>(opts =>
                    {
                        opts.PollIntervalMs = 100;
                        opts.BackoffScheduleSeconds = [1, 1, 1, 1];
                        opts.AnalyticsFlushIntervalSeconds = 60; // tests flush explicitly for determinism
                    });
                    services.AddSingleton<IMagicLinkEmailSender>(new CapturingMagicLinkEmailSender(SentMagicLinks));
                });
            });
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Container.DisposeAsync();
    }

    private static string GenerateMasterKey()
    {
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        return Convert.ToBase64String(key);
    }

    private sealed class CapturingMagicLinkEmailSender(ConcurrentQueue<(string Email, string Url)> sink) : IMagicLinkEmailSender
    {
        public Task SendMagicLinkAsync(string recipientEmail, string magicLinkUrl, CancellationToken ct = default)
        {
            sink.Enqueue((recipientEmail, magicLinkUrl));
            return Task.CompletedTask;
        }
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
