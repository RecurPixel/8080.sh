using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.Web.Pages.Endpoints;

public sealed class EndpointAnalyticsModel(
    AppDbContext db,
    EndpointSessionService sessionService) : PageModel
{
    public bool NotFoundView { get; private set; }
    public bool UnauthorizedView { get; private set; }
    public Guid EndpointId { get; private set; }
    public Endpoint Endpoint { get; private set; } = null!;
    public AnalyticsSummary Summary { get; private set; } = null!;
    public string HistogramSvg { get; private set; } = string.Empty;
    public string RouteBreakdownSvg { get; private set; } = string.Empty;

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

        Endpoint = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == id, ct);
        var since = DateTimeOffset.UtcNow.AddDays(-30);
        var rows = await db.AnalyticsHourly.AsNoTracking()
            .Where(a => a.EndpointId == id && a.BucketHour >= since)
            .OrderBy(a => a.BucketHour)
            .ToListAsync(ct);

        Summary = SvgAnalyticsRenderer.ComputeSummary(rows);
        HistogramSvg = SvgAnalyticsRenderer.RenderScoreHistogramSvg(Summary.ScoreBuckets, Endpoint.ReviewFloor, Endpoint.Threshold);
        RouteBreakdownSvg = SvgAnalyticsRenderer.RenderRouteBreakdownSvg(Summary);
        return Page();
    }
}
