using Eighty80.Application.Options;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Endpoints;
using Eighty80.Web.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Pages.Ops;

public sealed class OpsIndexModel(
    AppDbContext db,
    IOptions<EditionOptions> editionOptions,
    LocalAdminAuthService authService,
    DecisionCircuitBreaker circuitBreaker,
    TimeProvider timeProvider) : PageModel
{
    public sealed record OpsAccountRow(
        string Email,
        string PlanTier,
        int EventsUsedThisMonth,
        int MonthlyQuota,
        int EndpointCount,
        DateTimeOffset CreatedAt);

    public int TotalAccounts { get; private set; }
    public int FreeAccounts { get; private set; }
    public int ProAccounts { get; private set; }
    public int TeamAccounts { get; private set; }

    public int ActiveEndpointsTotal { get; private set; }
    public int ActivePermanentEndpoints { get; private set; }
    public int ActiveTemporaryEndpoints { get; private set; }

    public int Last24hIngested { get; private set; }
    public int Last24hForwarded { get; private set; }
    public int Last24hQuarantined { get; private set; }
    public int Last24hFailedDeliveries { get; private set; }

    public long Last24hTokensIn { get; private set; }
    public double Last24hAvgDecisionMs { get; private set; }

    public CircuitBreakerState ClefFlashState { get; private set; }
    public CircuitBreakerState JevState { get; private set; }

    public List<OpsAccountRow> Accounts { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!editionOptions.Value.IsCloud || !authService.IsCloudOpsConfigured)
        {
            return NotFound();
        }

        var opsAuth = await HttpContext.AuthenticateAsync(CloudOpsEndpoints.SchemeName);
        if (!opsAuth.Succeeded || opsAuth.Principal?.IsInRole(CloudOpsEndpoints.RoleName) != true)
        {
            if (User.Identity?.IsAuthenticated == true && User.IsInRole(CloudMagicLinkService.CloudUserRole))
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            return Redirect("/ops/login");
        }

        var now = timeProvider.GetUtcNow();
        var since24h = now.AddHours(-24);
        var hourCutoff = new DateTimeOffset(since24h.Year, since24h.Month, since24h.Day, since24h.Hour, 0, 0, TimeSpan.Zero);
        var monthStart = new DateOnly(now.Year, now.Month, 1);

        // 1. Accounts breakdown by plan tier
        var planGroups = await db.Accounts.AsNoTracking()
            .GroupBy(a => a.PlanTier)
            .Select(g => new { Tier = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        TotalAccounts = planGroups.Sum(g => g.Count);
        FreeAccounts = planGroups.Where(g => string.Equals(g.Tier, "free", StringComparison.OrdinalIgnoreCase)).Sum(g => g.Count);
        ProAccounts = planGroups.Where(g => string.Equals(g.Tier, "pro", StringComparison.OrdinalIgnoreCase)).Sum(g => g.Count);
        TeamAccounts = planGroups.Where(g => string.Equals(g.Tier, "team", StringComparison.OrdinalIgnoreCase)).Sum(g => g.Count);

        // 2. Active endpoints (permanent vs 24h temporary)
        var activeEndpoints = await db.Endpoints.AsNoTracking()
            .Where(e => e.Status == EndpointStatus.Active)
            .GroupBy(e => e.ExpiresAt == null)
            .Select(g => new { IsPermanent = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        ActivePermanentEndpoints = activeEndpoints.FirstOrDefault(g => g.IsPermanent)?.Count ?? 0;
        ActiveTemporaryEndpoints = activeEndpoints.FirstOrDefault(g => !g.IsPermanent)?.Count ?? 0;
        ActiveEndpointsTotal = ActivePermanentEndpoints + ActiveTemporaryEndpoints;

        // 3. 24h events from analytics_hourly
        var hourlyAgg = await db.AnalyticsHourly.AsNoTracking()
            .Where(a => a.BucketHour >= hourCutoff)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                TotalIn = g.Sum(x => x.TotalIn),
                Forwarded = g.Sum(x => x.ForwardedCnt),
                Quarantined = g.Sum(x => x.QuarantinedCnt),
                Failed = g.Sum(x => x.FailedDeliveries)
            })
            .SingleOrDefaultAsync(ct);

        if (hourlyAgg is not null)
        {
            Last24hIngested = hourlyAgg.TotalIn;
            Last24hForwarded = hourlyAgg.Forwarded;
            Last24hQuarantined = hourlyAgg.Quarantined;
            Last24hFailedDeliveries = hourlyAgg.Failed;
        }

        // 4. 24h AI usage from events metadata only (never reads event_payloads)
        var aiAgg = await db.Events.AsNoTracking()
            .Where(e => e.ReceivedAt >= since24h)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                TokensIn = g.Sum(e => (long?)e.TokensIn) ?? 0L,
                AvgMs = g.Average(e => (double?)e.DecisionMs)
            })
            .SingleOrDefaultAsync(ct);

        if (aiAgg is not null)
        {
            Last24hTokensIn = aiAgg.TokensIn;
            Last24hAvgDecisionMs = aiAgg.AvgMs.HasValue ? Math.Round(aiAgg.AvgMs.Value, 1) : 0.0;
        }

        // 5. Managed provider circuit breakers
        ClefFlashState = circuitBreaker.GetState(ClefFlashDecisionEngine.Key);
        JevState = circuitBreaker.GetState(JevDecisionEngine.Key);

        // 6. Latest 50 accounts metadata table (read-only; zero payloads/secrets)
        var latestAccounts = await db.Accounts.AsNoTracking()
            .OrderByDescending(a => a.CreatedAt)
            .Take(50)
            .ToListAsync(ct);

        var accountIds = latestAccounts.Select(a => a.Id).ToList();
        var usageMap = accountIds.Count == 0
            ? []
            : await db.AccountUsageMonthly.AsNoTracking()
                .Where(u => accountIds.Contains(u.AccountId) && u.MonthStart == monthStart)
                .ToDictionaryAsync(u => u.AccountId, u => u.EventsIngested, ct);

        var epCountMap = accountIds.Count == 0
            ? []
            : await db.Endpoints.AsNoTracking()
                .Where(e => e.AccountId != null && accountIds.Contains(e.AccountId.Value))
                .GroupBy(e => e.AccountId!.Value)
                .Select(g => new { AccountId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.AccountId, x => x.Count, ct);

        Accounts = latestAccounts
            .Select(a => new OpsAccountRow(
                a.Email,
                a.PlanTier,
                usageMap.GetValueOrDefault(a.Id, 0),
                a.MonthlyQuota,
                epCountMap.GetValueOrDefault(a.Id, 0),
                a.CreatedAt))
            .ToList();

        return Page();
    }

    public static string BreakerCssClass(CircuitBreakerState state) => state switch
    {
        CircuitBreakerState.Closed => "text-forwarded",
        CircuitBreakerState.HalfOpen => "text-review",
        _ => "text-danger"
    };
}
