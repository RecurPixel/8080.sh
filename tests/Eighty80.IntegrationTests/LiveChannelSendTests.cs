using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Outbox;
using Eighty80.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using RecurPixel.Notify;
using Xunit.Abstractions;

namespace Eighty80.IntegrationTests;

/// <summary>
/// Opt-in live send verification harness for all 9 RecurPixel.Notify v0.4.0 dynamic channels
/// routed through AesGcmSecretProtector (Row AAD) -> DestinationDispatcher.
/// Skips cleanly offline unless EIGHTY80_RUN_LIVE_CHANNELS=1 is set (e.g. via ./scripts/test-live-channels.sh).
/// Deliberately NOT attached to PostgresCollection so it runs without Testcontainers.
/// </summary>
public sealed class LiveChannelSendTests(ITestOutputHelper output)
{
    private sealed record ChannelSpec(
        DestinationChannel Channel,
        string DisplayName,
        Func<string?> ConfigFactory,
        string[] SecretEnvValues);

    private sealed record ChannelRunRow(
        string Channel,
        string Status,
        string LatencyMs,
        string Notes);

    [Fact]
    public async Task All9DynamicChannels_LiveSendVerification()
    {
        if (Environment.GetEnvironmentVariable("EIGHTY80_RUN_LIVE_CHANNELS") != "1")
        {
            output.WriteLine("SKIPPED: Set EIGHTY80_RUN_LIVE_CHANNELS=1 and LIVE_* env vars (e.g. via ./scripts/test-live-channels.sh).");
            return;
        }

        var keyBytes = new byte[SecretProtectorOptions.RequiredKeyBytes];
        RandomNumberGenerator.Fill(keyBytes);
        var protectorOptions = new SecretProtectorOptions(1, new Dictionary<byte, byte[]> { [1] = keyBytes });
        using var protector = new AesGcmSecretProtector(protectorOptions);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISecretProtector>(protector);
        services.AddSingleton<DestinationDispatcher>();

        // Exact RecurPixel.Notify v0.4.0 dynamic parameterless registration (all 9 channels)
        services.AddRecurPixelNotify(_ => { }, _ => { });
        services.AddWebhookChannel();
        services.AddSlackChannel();
        services.AddDiscordChannel();
        services.AddTeamsChannel();
        services.AddTelegramChannel();
        services.AddGoogleChatChannel();
        services.AddPagerDutyChannel();
        services.AddNtfyChannel();
        services.AddPushoverChannel();

        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<DestinationDispatcher>();

        var endpoint = new Endpoint
        {
            Id = Guid.CreateVersion7(),
            Slug = "live-channel-verify",
            SourcePreset = SourcePreset.Stripe,
            ActiveRuleVersion = 1
        };

        var ev = new WebhookEvent
        {
            Id = Guid.CreateVersion7(),
            EndpointId = endpoint.Id,
            SourceLabel = "invoice.payment_failed",
            RuleVersion = 1,
            Route = EventRoute.Forwarded,
            Score = 0.94f,
            ReceivedAt = DateTimeOffset.UtcNow
        };

        const string cleanedPayload =
            """{"id":"evt_live_verify","type":"invoice.payment_failed","livemode":true,"data":{"object":{"status":"open","amount_due":25000,"amount_due_formatted":"250.00 USD","currency":"usd"}}}""";
        var alert = AlertFormatter.FormatEventAlert(endpoint, ev, cleanedPayload);

        var specs = BuildChannelSpecs();
        var rows = new List<ChannelRunRow>(specs.Count);
        var failedCount = 0;

        foreach (var spec in specs)
        {
            var configJson = spec.ConfigFactory();
            if (configJson is null)
            {
                rows.Add(new ChannelRunRow(spec.DisplayName, "SKIPPED (no key)", "—", "Env var(s) not set"));
                continue;
            }

            var destId = Guid.CreateVersion7();
            var encrypted = protector.ProtectString(configJson, "destinations", destId, "config_json_enc");
            var destination = new Destination
            {
                Id = destId,
                EndpointId = endpoint.Id,
                Channel = spec.Channel,
                ConfigJsonEnc = encrypted,
                Enabled = true
            };

            var sw = Stopwatch.StartNew();
            NotifyResult result;
            try
            {
                result = await dispatcher.DispatchAsync(destination, Guid.CreateVersion7(), alert);
            }
            catch (Exception ex)
            {
                sw.Stop();
                failedCount++;
                var msg = ScrubSecrets(ex.Message, spec.SecretEnvValues);
                rows.Add(new ChannelRunRow(spec.DisplayName, "FAIL", sw.ElapsedMilliseconds.ToString(), $"Exception: {msg}"));
                continue;
            }

            sw.Stop();
            if (result.Success)
            {
                var statusNote = result.StatusCode.HasValue ? $"HTTP {result.StatusCode.Value}" : "OK";
                rows.Add(new ChannelRunRow(spec.DisplayName, "PASS", sw.ElapsedMilliseconds.ToString(), statusNote));
            }
            else
            {
                failedCount++;
                var kind = result.FailureKind?.ToString() ?? "Unknown";
                var http = result.StatusCode.HasValue ? $"HTTP {result.StatusCode.Value} " : string.Empty;
                var err = ScrubSecrets(result.Error ?? "Delivery failed.", spec.SecretEnvValues);
                rows.Add(new ChannelRunRow(spec.DisplayName, "FAIL", sw.ElapsedMilliseconds.ToString(), $"{http}{kind}: {err}"));
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("| Channel | Status | Latency (ms) | Notes |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var r in rows)
        {
            sb.AppendLine($"| {r.Channel} | {r.Status} | {r.LatencyMs} | {r.Notes.Replace('|', '/')} |");
        }

        output.WriteLine(sb.ToString());
        Console.WriteLine(sb.ToString());

        Assert.Equal(0, failedCount);
    }

    private static List<ChannelSpec> BuildChannelSpecs()
    {
        var webhookUrl = Env("LIVE_WEBHOOK_URL");
        var webhookSecret = Env("LIVE_WEBHOOK_SECRET");
        var slackUrl = Env("LIVE_SLACK_WEBHOOK_URL");
        var discordUrl = Env("LIVE_DISCORD_WEBHOOK_URL");
        var tgToken = Env("LIVE_TELEGRAM_BOT_TOKEN");
        var tgChat = Env("LIVE_TELEGRAM_CHAT_ID");
        var teamsUrl = Env("LIVE_TEAMS_WEBHOOK_URL");
        var gchatUrl = Env("LIVE_GOOGLECHAT_WEBHOOK_URL");
        var pdKey = Env("LIVE_PAGERDUTY_ROUTING_KEY");
        var ntfyUrl = Env("LIVE_NTFY_TOPIC_URL");
        var poApp = Env("LIVE_PUSHOVER_APP_TOKEN");
        var poUser = Env("LIVE_PUSHOVER_USER_KEY");

        return
        [
            new(
                DestinationChannel.Webhook,
                "Webhook",
                () => webhookUrl is null ? null : JsonSerializer.Serialize(new { url = webhookUrl, signingSecret = webhookSecret }),
                NonEmpty(webhookUrl, webhookSecret)),
            new(
                DestinationChannel.Slack,
                "Slack",
                () => slackUrl is null ? null : JsonSerializer.Serialize(new { webhookUrl = slackUrl }),
                NonEmpty(slackUrl)),
            new(
                DestinationChannel.Discord,
                "Discord",
                () => discordUrl is null ? null : JsonSerializer.Serialize(new { webhookUrl = discordUrl }),
                NonEmpty(discordUrl)),
            new(
                DestinationChannel.Telegram,
                "Telegram",
                () => tgToken is null || tgChat is null ? null : JsonSerializer.Serialize(new { botToken = tgToken, chatId = tgChat }),
                NonEmpty(tgToken, tgChat)),
            new(
                DestinationChannel.Teams,
                "Teams",
                () => teamsUrl is null ? null : JsonSerializer.Serialize(new { webhookUrl = teamsUrl }),
                NonEmpty(teamsUrl)),
            new(
                DestinationChannel.GoogleChat,
                "GoogleChat",
                () => gchatUrl is null ? null : JsonSerializer.Serialize(new { webhookUrl = gchatUrl }),
                NonEmpty(gchatUrl)),
            new(
                DestinationChannel.PagerDuty,
                "PagerDuty",
                () => pdKey is null ? null : JsonSerializer.Serialize(new { routingKey = pdKey }),
                NonEmpty(pdKey)),
            new(
                DestinationChannel.Ntfy,
                "Ntfy",
                () => ntfyUrl is null ? null : JsonSerializer.Serialize(new { url = ntfyUrl }),
                NonEmpty(ntfyUrl)),
            new(
                DestinationChannel.Pushover,
                "Pushover",
                () => poApp is null || poUser is null ? null : JsonSerializer.Serialize(new { appToken = poApp, userKey = poUser }),
                NonEmpty(poApp, poUser))
        ];
    }

    private static string? Env(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    private static string[] NonEmpty(params string?[] values) =>
        values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToArray();

    private static string ScrubSecrets(string input, string[] secrets)
    {
        var safe = input;
        foreach (var s in secrets)
        {
            if (s.Length >= 4)
            {
                safe = safe.Replace(s, "[REDACTED]", StringComparison.Ordinal);
            }
        }

        return safe.Length > 200 ? safe[..200] + "..." : safe;
    }
}
