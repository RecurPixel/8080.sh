using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using RecurPixel.Notify;
using RecurPixel.Notify.Channels;

namespace Eighty80.Infrastructure.Outbox;

/// <summary>
/// Decrypts destination config at dispatch time with Row AAD and sends through
/// RecurPixel.Notify v0.4.0 keyed IDynamicNotificationChannel services.
/// </summary>
public sealed class DestinationDispatcher(
    IServiceProvider services,
    ISecretProtector secretProtector)
{
    public async Task<NotifyResult> DispatchAsync(
        Destination destination,
        Guid deliveryId,
        FormattedAlert alert,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(alert);

        var configJson = secretProtector.UnprotectString(
            destination.ConfigJsonEnc,
            "destinations",
            destination.Id,
            "config_json_enc");

        var (channelOverride, toAddress) = BuildChannelOverride(destination.Channel, configJson, deliveryId);
        var channelKey = $"{destination.Channel.ToString().ToLowerInvariant()}:default";
        var channel = services.GetRequiredKeyedService<INotificationChannel>(channelKey);

        if (channel is not IDynamicNotificationChannel dynamicChannel)
        {
            throw new InvalidOperationException($"Channel '{channelKey}' does not support dynamic overrides.");
        }

        var body = destination.Channel == DestinationChannel.Webhook
            ? alert.WebhookJsonBody
            : alert.Body;

        var payload = new NotificationPayload
        {
            To = toAddress,
            Subject = alert.Subject,
            Body = body,
            Metadata = new Dictionary<string, object>
            {
                ["delivery_id"] = deliveryId.ToString("D")
            }
        };

        return await dynamicChannel.SendAsync(payload, channelOverride, ct);
    }

    private static (NotificationChannelOverride Override, string To) BuildChannelOverride(
        DestinationChannel channel,
        string configJson,
        Guid deliveryId)
    {
        using var doc = JsonDocument.Parse(configJson);
        var root = doc.RootElement;

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["delivery_id"] = deliveryId.ToString("D")
        };

        string? destination = null;
        string? credential = null;

        switch (channel)
        {
            case DestinationChannel.Webhook:
                destination = GetString(root, "url", "webhookUrl", "destination");
                credential = GetString(root, "signingSecret", "secret", "credential");
                CopyOptional(root, properties, "previous_secret", "previousSecret", "previous_secret");
                CopyOptional(root, properties, "content_type", "contentType", "content_type");
                CopyOptional(root, properties, "delivery_id_header", "deliveryIdHeader", "delivery_id_header");
                break;

            case DestinationChannel.Slack:
            case DestinationChannel.Discord:
            case DestinationChannel.Teams:
                destination = GetString(root, "webhookUrl", "url", "destination");
                credential = GetString(root, "credential", "botToken");
                break;

            case DestinationChannel.GoogleChat:
                destination = GetString(root, "webhookUrl", "url", "destination");
                CopyOptional(root, properties, "thread_key", "threadKey", "thread_key");
                break;

            case DestinationChannel.Telegram:
                destination = GetString(root, "chatId", "destination");
                credential = GetString(root, "botToken", "credential");
                CopyOptional(root, properties, "parse_mode", "parseMode", "parse_mode");
                break;

            case DestinationChannel.PagerDuty:
                destination = GetString(root, "endpointUrl", "url", "destination");
                credential = GetString(root, "routingKey", "credential");
                CopyOptional(root, properties, "severity", "severity");
                CopyOptional(root, properties, "dedup_key", "dedupKey", "dedup_key");
                break;

            case DestinationChannel.Ntfy:
                destination = GetString(root, "url", "topic", "destination");
                credential = GetString(root, "token", "accessToken", "credential");
                CopyOptional(root, properties, "priority", "priority");
                break;

            case DestinationChannel.Pushover:
                destination = GetString(root, "userKey", "destination");
                credential = GetString(root, "token", "appToken", "credential");
                CopyOptional(root, properties, "priority", "priority");
                CopyOptional(root, properties, "sound", "sound");
                break;
        }

        if (root.TryGetProperty("properties", out var extraProps) && extraProps.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in extraProps.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } v)
                {
                    properties[prop.Name] = v;
                }
            }
        }

        var overrideObj = new NotificationChannelOverride
        {
            Destination = destination ?? string.Empty,
            Credential = credential,
            Properties = properties
        };

        return (overrideObj, destination ?? string.Empty);
    }

    private static string? GetString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }

        return null;
    }

    private static void CopyOptional(
        JsonElement obj,
        Dictionary<string, string> target,
        string targetKey,
        params string[] sourceNames)
    {
        var value = GetString(obj, sourceNames);
        if (value is not null)
        {
            target[targetKey] = value;
        }
    }
}
