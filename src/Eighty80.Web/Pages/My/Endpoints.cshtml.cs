using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.Web.Pages.My;

public sealed class MyEndpointsModel(
    AppDbContext db,
    IOptions<EditionOptions> editionOptions,
    IConfiguration configuration,
    TimeProvider timeProvider) : PageModel
{
    public Account Account { get; private set; } = null!;
    public List<Endpoint> Endpoints { get; private set; } = [];
    public int EventsUsedThisMonth { get; private set; }
    public string? PaddleCheckoutUrl { get; private set; }
    public string? CreatedIngestUrl { get; private set; }
    public string? CreatedFeedUrl { get; private set; }
    public string? StatusMessage { get; private set; }

    public int UsagePercent => Account is { MonthlyQuota: > 0 }
        ? (int)Math.Min(100, Math.Round((double)EventsUsedThisMonth / Account.MonthlyQuota * 100.0))
        : 0;

    public int UsageBarWidth => Account is { MonthlyQuota: > 0 }
        ? (int)Math.Min(240, Math.Round((double)EventsUsedThisMonth / Account.MonthlyQuota * 240.0))
        : 0;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return NotFound();
        }

        if (!CloudMagicLinkService.TryGetAccountId(User, out var accountId))
        {
            return Challenge();
        }

        if (!await LoadAsync(accountId, ct))
        {
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Redirect("/signin");
        }

        return Page();
    }

    public async Task<IActionResult> OnPostCreateAsync(string? slug, string? preset, string? ruleText, CancellationToken ct)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return NotFound();
        }

        if (!CloudMagicLinkService.TryGetAccountId(User, out var accountId))
        {
            return Challenge();
        }

        var epId = Guid.CreateVersion7();
        var ingestToken = EndpointSessionService.GenerateOpaqueToken("ing");
        var manageToken = EndpointSessionService.GenerateOpaqueToken("mng");
        var feedToken = EndpointSessionService.GenerateOpaqueToken("fed");

        var parsedPreset = Enum.TryParse<SourcePreset>(preset, ignoreCase: true, out var p) ? p : SourcePreset.Stripe;
        var finalRule = string.IsNullOrWhiteSpace(ruleText) ? "Did a payment over $100 fail?" : ruleText.Trim();
        if (finalRule.Length > 200)
        {
            finalRule = finalRule[..200];
        }

        var now = timeProvider.GetUtcNow();
        var ep = new Endpoint
        {
            Id = epId,
            AccountId = accountId,
            Slug = string.IsNullOrWhiteSpace(slug) ? $"ep-{epId.ToString("N")[^8..]}" : slug.Trim(),
            IngestTokenHash = EndpointSessionService.ComputeSha256HexLower(ingestToken),
            ManageTokenHash = EndpointSessionService.ComputeSha256HexLower(manageToken),
            FeedTokenHash = EndpointSessionService.ComputeSha256HexLower(feedToken),
            Status = EndpointStatus.Active,
            SourcePreset = parsedPreset,
            AllowlistPaths = "[]",
            Threshold = 0.80f,
            ReviewFloor = 0.45f,
            MaxAlertsPerMin = 10,
            AiProvider = "default",
            ActiveRuleVersion = 1,
            ExpiresAt = null,
            CreatedAt = now
        };

        db.Endpoints.Add(ep);
        db.EndpointRules.Add(new EndpointRule
        {
            EndpointId = epId,
            Version = 1,
            RuleText = finalRule,
            RuleMode = "ai_bool",
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        CreatedIngestUrl = $"{baseUrl}/in/{ingestToken}";
        CreatedFeedUrl = $"{baseUrl}/feed/{feedToken}.json";
        StatusMessage = $"Created permanent endpoint {ep.Slug}.";

        await LoadAsync(accountId, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostTogglePauseAsync(Guid endpointId, CancellationToken ct)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return NotFound();
        }

        if (!CloudMagicLinkService.TryGetAccountId(User, out var accountId))
        {
            return Challenge();
        }

        var ep = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == endpointId && e.AccountId == accountId, ct);
        if (ep is null)
        {
            return NotFound();
        }

        ep.Status = ep.Status == EndpointStatus.Paused ? EndpointStatus.Active : EndpointStatus.Paused;
        await db.SaveChangesAsync(ct);
        StatusMessage = $"{ep.Slug} is now {ep.Status.ToString().ToLowerInvariant()}.";

        await LoadAsync(accountId, ct);
        return Page();
    }

    private async Task<bool> LoadAsync(Guid accountId, CancellationToken ct)
    {
        var account = await db.Accounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null)
        {
            return false;
        }

        Account = account;
        var now = timeProvider.GetUtcNow();
        var monthStart = new DateOnly(now.Year, now.Month, 1);

        EventsUsedThisMonth = await db.AccountUsageMonthly.AsNoTracking()
            .Where(u => u.AccountId == accountId && u.MonthStart == monthStart)
            .Select(u => u.EventsIngested)
            .SingleOrDefaultAsync(ct);

        Endpoints = await db.Endpoints.AsNoTracking()
            .Where(e => e.AccountId == accountId)
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync(ct);

        PaddleCheckoutUrl = configuration["EIGHTY80_PADDLE_CHECKOUT_URL"];
        return true;
    }
}
