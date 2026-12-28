using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Infrastructure.Outbox;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.Web.Pages.Endpoints;

public sealed class EndpointIndexModel(
    AppDbContext db,
    EndpointSessionService sessionService,
    ISecretProtector secretProtector,
    DestinationDispatcher dispatcher,
    DecisionCircuitBreaker circuitBreaker,
    IOptions<EditionOptions> editionOptions,
    IOptions<CloudAbuseOptions> abuseOptions) : PageModel
{
    public bool NotFoundView { get; private set; }
    public bool UnauthorizedView { get; private set; }
    public Guid EndpointId { get; private set; }
    public Endpoint Endpoint { get; private set; } = null!;
    public EndpointRule? ActiveRule { get; private set; }
    public List<Destination> Destinations { get; private set; } = [];
    public List<WebhookEvent> RecentEvents { get; private set; } = [];
    public List<(string Variant, string Message)> Banners { get; private set; } = [];
    public int TodayTotal { get; private set; }
    public int TodayForwarded { get; private set; }
    public int TodayQuarantined { get; private set; }
    public bool IsWizardMode => Destinations.Count == 0 && RecentEvents.Count == 0;
    public bool ShowAnonymousSaveBanner => editionOptions.Value.IsCloud && Endpoint.ExpiresAt.HasValue;
    public string? StatusMessage { get; private set; }
    public string? ErrorMessage { get; private set; }
    public string? InitialIngestUrl { get; private set; }
    public string? InitialFeedUrl { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken ct)
    {
        EndpointId = id;
        if (!await db.Endpoints.AsNoTracking().AnyAsync(e => e.Id == id, ct))
        {
            NotFoundView = true;
            Response.StatusCode = StatusCodes.Status404NotFound;
            return Page();
        }

        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            UnauthorizedView = true;
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Page();
        }

        var (ingestToken, feedToken) = sessionService.ConsumeOneTimeTokensCookie(HttpContext, id);
        if (!string.IsNullOrWhiteSpace(ingestToken))
        {
            var baseUrl = $"{Request.Scheme}://{Request.Host}";
            InitialIngestUrl = $"{baseUrl}/in/{ingestToken}";
            InitialFeedUrl = !string.IsNullOrWhiteSpace(feedToken) ? $"{baseUrl}/feed/{feedToken}.json" : null;
        }

        await LoadAsync(id, ct);
        if (string.Equals(Request.Query["saved"], "1", StringComparison.Ordinal))
        {
            StatusMessage = "Saved permanently under your account.";
        }

        return Page();
    }

    public async Task<IActionResult> OnPostUpdateRuleAsync(
        Guid id,
        string ruleText,
        float threshold,
        float reviewFloor,
        CancellationToken ct)
    {
        EndpointId = id;
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        var trimmed = ruleText?.Trim() ?? string.Empty;
        if (trimmed.Length is < 1 or > 200)
        {
            ErrorMessage = "Rule text must be between 1 and 200 characters.";
            await LoadAsync(id, ct);
            return Page();
        }

        if (threshold is < 0.05f or > 0.99f || reviewFloor < 0f || reviewFloor >= threshold)
        {
            ErrorMessage = "Threshold must be 0.05–0.99 and Review Floor must be >= 0 and < Threshold.";
            await LoadAsync(id, ct);
            return Page();
        }

        var ep = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == id, ct);
        if (ep is null)
        {
            return NotFound();
        }

        var nextVersion = ep.ActiveRuleVersion + 1;
        ep.ActiveRuleVersion = nextVersion;
        ep.Threshold = threshold;
        ep.ReviewFloor = reviewFloor;

        db.EndpointRules.Add(new EndpointRule
        {
            EndpointId = id,
            Version = nextVersion,
            RuleText = trimmed,
            RuleMode = ep.AiProvider == "rules" ? "deterministic_path" : "ai_bool",
            CreatedAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
        StatusMessage = $"Saved Rule v{nextVersion}.";
        await LoadAsync(id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAddDestinationAsync(
        Guid id,
        string channel,
        string target,
        string? credential,
        CancellationToken ct)
    {
        EndpointId = id;
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        if (!Enum.TryParse<DestinationChannel>(channel, ignoreCase: true, out var parsedChannel))
        {
            ErrorMessage = "Unsupported destination channel.";
            await LoadAsync(id, ct);
            return Page();
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            ErrorMessage = "Destination URL or chat/user key is required.";
            await LoadAsync(id, ct);
            return Page();
        }

        if (parsedChannel is DestinationChannel.Webhook or DestinationChannel.Slack or DestinationChannel.Discord or DestinationChannel.Teams or DestinationChannel.GoogleChat or DestinationChannel.Ntfy)
        {
            if (!Uri.TryCreate(target.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            {
                ErrorMessage = "Please enter a valid http(s) webhook URL.";
                await LoadAsync(id, ct);
                return Page();
            }

            if (uri.Scheme != "https" && !editionOptions.Value.EffectiveAllowHttpDestinations)
            {
                ErrorMessage = editionOptions.Value.IsCloud
                    ? "HTTPS URL is required in Cloud mode."
                    : "HTTPS URL is required (or set EIGHTY80_ALLOW_HTTP_DESTINATIONS=true in SelfHosted).";
                await LoadAsync(id, ct);
                return Page();
            }

            if (editionOptions.Value.IsCloud &&
                (uri.IsLoopback ||
                 string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(uri.Host, "169.254.169.254", StringComparison.OrdinalIgnoreCase)))
            {
                ErrorMessage = "Private or loopback destination URLs are not allowed in Cloud mode.";
                await LoadAsync(id, ct);
                return Page();
            }
        }

        var dest = new Destination
        {
            Id = Guid.CreateVersion7(),
            EndpointId = id,
            Channel = parsedChannel,
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow
        };

        var configJson = BuildConfigJson(parsedChannel, target.Trim(), credential?.Trim());
        dest.ConfigJsonEnc = secretProtector.ProtectString(configJson, "destinations", dest.Id, "config_json_enc");

        db.Destinations.Add(dest);
        await db.SaveChangesAsync(ct);

        StatusMessage = $"Added {parsedChannel} destination.";
        await LoadAsync(id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostTestDestinationAsync(Guid id, Guid destinationId, CancellationToken ct)
    {
        EndpointId = id;
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        var ep = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, ct);
        var dest = await db.Destinations.AsNoTracking().SingleOrDefaultAsync(d => d.Id == destinationId && d.EndpointId == id, ct);
        if (ep is null || dest is null)
        {
            return NotFound();
        }

        var result = await dispatcher.DispatchAsync(dest, Guid.CreateVersion7(), AlertFormatter.FormatTestAlert(ep), ct);
        if (result.Success)
        {
            StatusMessage = $"Test message delivered to {dest.Channel}.";
        }
        else
        {
            ErrorMessage = $"Test failed ({result.FailureKind}): {result.Error}";
        }

        await LoadAsync(id, ct);
        return Page();
    }

    private async Task LoadAsync(Guid id, CancellationToken ct)
    {
        Endpoint = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == id, ct);
        ActiveRule = await db.EndpointRules.AsNoTracking()
            .SingleOrDefaultAsync(r => r.EndpointId == id && r.Version == Endpoint.ActiveRuleVersion, ct);
        Destinations = await db.Destinations.AsNoTracking()
            .Where(d => d.EndpointId == id)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
        RecentEvents = await db.Events.AsNoTracking()
            .Where(e => e.EndpointId == id)
            .OrderByDescending(e => e.ReceivedAt)
            .Take(10)
            .ToListAsync(ct);

        var todayStart = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var todayRows = await db.AnalyticsHourly.AsNoTracking()
            .Where(a => a.EndpointId == id && a.BucketHour >= todayStart)
            .ToListAsync(ct);
        TodayTotal = todayRows.Sum(a => a.TotalIn);
        TodayForwarded = todayRows.Sum(a => a.ForwardedCnt);
        TodayQuarantined = todayRows.Sum(a => a.QuarantinedCnt);

        BuildBanners();
        if (editionOptions.Value.IsCloud && !Endpoint.AccountId.HasValue && abuseOptions.Value.AnonEventCap > 0)
        {
            var anonScored = await db.Events.AsNoTracking()
                .CountAsync(e => e.EndpointId == id && e.Route != EventRoute.Held, ct);
            if (anonScored >= abuseOptions.Value.AnonEventCap)
            {
                Banners.Add(("warn", $"Anonymous endpoints include {abuseOptions.Value.AnonEventCap} free scored events. Sign in to raise your limit to 500/mo."));
            }
        }
    }

    private void BuildBanners()
    {
        if (Endpoint.Status == EndpointStatus.Paused)
        {
            Banners.Add(("warn", "Endpoint is paused. Incoming webhooks are accepted and stored as Held without scoring or delivery."));
        }

        if (!ShowAnonymousSaveBanner &&
            Endpoint.ExpiresAt.HasValue &&
            Endpoint.ExpiresAt.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(6))
        {
            var hrs = Math.Max(0, (int)(Endpoint.ExpiresAt.Value - DateTimeOffset.UtcNow).TotalHours);
            Banners.Add(("info", $"Anonymous sandbox expires in ~{hrs}h ({Endpoint.ExpiresAt.Value.ToUniversalTime():u})."));
        }

        var pausedDests = Destinations.Where(d => !d.Enabled).ToList();
        if (pausedDests.Count > 0)
        {
            Banners.Add(("danger", $"{pausedDests.Count} destination(s) auto-paused after repeated terminal failures. Review and re-enable in Settings."));
        }

        var provider = Endpoint.AiProvider == "default" ? "clef_flash" : Endpoint.AiProvider;
        if (circuitBreaker.GetState(provider) == CircuitBreakerState.Open)
        {
            Banners.Add(("unscored", $"Scoring provider '{provider}' is degraded (circuit breaker open). Up to 5 events/min forward as Unscored; excess are Held."));
        }
    }

    private static string BuildConfigJson(DestinationChannel channel, string target, string? credential) =>
        channel switch
        {
            DestinationChannel.Webhook => JsonSerializer.Serialize(new { url = target, signingSecret = credential }),
            DestinationChannel.Telegram => JsonSerializer.Serialize(new { chatId = target, botToken = credential }),
            DestinationChannel.Pushover => JsonSerializer.Serialize(new { userKey = target, token = credential }),
            DestinationChannel.PagerDuty => JsonSerializer.Serialize(new { endpointUrl = target, routingKey = credential }),
            DestinationChannel.Ntfy => JsonSerializer.Serialize(new { url = target, token = credential }),
            _ => JsonSerializer.Serialize(new { webhookUrl = target, credential })
        };
}
