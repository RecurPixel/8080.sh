using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.Web.Pages.Endpoints;

public sealed class EndpointEventsModel(
    AppDbContext db,
    EndpointSessionService sessionService) : PageModel
{
    public bool NotFoundView { get; private set; }
    public bool UnauthorizedView { get; private set; }
    public Guid EndpointId { get; private set; }
    public Endpoint Endpoint { get; private set; } = null!;
    public List<WebhookEvent> Events { get; private set; } = [];

    [BindProperty(SupportsGet = true)] public string? RouteFilter { get; set; }
    [BindProperty(SupportsGet = true)] public float? MinScore { get; set; }
    [BindProperty(SupportsGet = true)] public float? MaxScore { get; set; }
    [BindProperty(SupportsGet = true)] public string? FeedbackFilter { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? FromDate { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? ToDate { get; set; }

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

        var query = db.Events.AsNoTracking().Where(e => e.EndpointId == id);

        if (!string.IsNullOrWhiteSpace(RouteFilter) &&
            Enum.TryParse<EventRoute>(RouteFilter, ignoreCase: true, out var routeEnum))
        {
            query = query.Where(e => e.Route == routeEnum);
        }

        if (MinScore.HasValue)
        {
            query = query.Where(e => e.Score >= MinScore.Value);
        }

        if (MaxScore.HasValue)
        {
            query = query.Where(e => e.Score <= MaxScore.Value);
        }

        if (!string.IsNullOrWhiteSpace(FeedbackFilter))
        {
            if (FeedbackFilter == "none")
            {
                query = query.Where(e => e.Feedback == null);
            }
            else
            {
                query = query.Where(e => e.Feedback == FeedbackFilter);
            }
        }

        if (FromDate.HasValue)
        {
            var fromDt = new DateTimeOffset(FromDate.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero);
            query = query.Where(e => e.ReceivedAt >= fromDt);
        }

        if (ToDate.HasValue)
        {
            var toDt = new DateTimeOffset(ToDate.Value.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero);
            query = query.Where(e => e.ReceivedAt < toDt);
        }

        Events = await query
            .OrderByDescending(e => e.ReceivedAt)
            .Take(100)
            .ToListAsync(ct);

        if (Request.Headers.ContainsKey("HX-Request"))
        {
            return Partial("_EventRows", (id, (IReadOnlyList<WebhookEvent>)Events, Endpoint.ReviewFloor, Endpoint.Threshold));
        }

        return Page();
    }
}
