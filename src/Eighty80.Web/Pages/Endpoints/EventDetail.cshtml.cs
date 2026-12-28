using Eighty80.Application.Abstractions;
using Eighty80.Domain.Entities;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Eighty80.Web.Pages.Endpoints;

public sealed class EventDetailModel(
    AppDbContext db,
    EndpointSessionService sessionService,
    IAnalyticsCollector analyticsCollector) : PageModel
{
    public Guid EndpointId { get; private set; }
    public WebhookEvent Event { get; private set; } = null!;
    public string? CleanedPayload { get; private set; }
    public string? RuleText { get; private set; }
    public float ReviewFloor { get; private set; }
    public float Threshold { get; private set; }
    public List<OutboxJob> Deliveries { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(Guid id, Guid eventId, CancellationToken ct)
    {
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        if (!await LoadAsync(id, eventId, ct))
        {
            return NotFound();
        }

        return Partial("_EventDrawer", (EndpointId, Event, CleanedPayload, RuleText, ReviewFloor, Threshold, (IReadOnlyList<OutboxJob>)Deliveries, false));
    }

    public async Task<IActionResult> OnPostFeedbackAsync(
        Guid id,
        Guid eventId,
        [FromForm] string feedback,
        CancellationToken ct)
    {
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        if (feedback is not ("should_have_sent" or "correctly_dropped"))
        {
            return BadRequest("Invalid feedback value.");
        }

        var ev = await db.Events.SingleOrDefaultAsync(e => e.Id == eventId && e.EndpointId == id, ct);
        if (ev is null)
        {
            return NotFound();
        }

        var previous = ev.Feedback;
        ev.Feedback = feedback;
        ev.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        if (previous != feedback)
        {
            analyticsCollector.Record(new AnalyticsSample(
                id,
                ev.ReceivedAt,
                ev.Route,
                Score: null,
                DecisionMs: null,
                FeedbackFalsePositive: feedback == "correctly_dropped",
                FeedbackFalseNegative: feedback == "should_have_sent",
                IncrementTotalIn: false));
            await analyticsCollector.FlushAsync(ct);
        }

        await LoadAsync(id, eventId, ct);
        return Partial("_EventDrawer", (EndpointId, Event, CleanedPayload, RuleText, ReviewFloor, Threshold, (IReadOnlyList<OutboxJob>)Deliveries, true));
    }

    private async Task<bool> LoadAsync(Guid id, Guid eventId, CancellationToken ct)
    {
        EndpointId = id;
        var ep = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, ct);
        var ev = await db.Events.AsNoTracking().SingleOrDefaultAsync(e => e.Id == eventId && e.EndpointId == id, ct);
        if (ep is null || ev is null)
        {
            return false;
        }

        Event = ev;
        ReviewFloor = ep.ReviewFloor;
        Threshold = ep.Threshold;

        CleanedPayload = await db.EventPayloads.AsNoTracking()
            .Where(p => p.EventId == eventId)
            .OrderByDescending(p => p.ReceivedAt)
            .Select(p => p.CleanedPayload)
            .FirstOrDefaultAsync(ct);

        RuleText = await db.EndpointRules.AsNoTracking()
            .Where(r => r.EndpointId == id && r.Version == ev.RuleVersion)
            .Select(r => r.RuleText)
            .SingleOrDefaultAsync(ct);

        Deliveries = await db.OutboxJobs.AsNoTracking()
            .Where(j => j.EventId == eventId)
            .OrderBy(j => j.CreatedAt)
            .ToListAsync(ct);

        return true;
    }
}
