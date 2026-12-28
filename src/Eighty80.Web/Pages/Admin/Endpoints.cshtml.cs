using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.Web.Pages.Admin;

[Authorize(Policy = "Admin")]
public sealed class AdminEndpointsModel(AppDbContext db) : PageModel
{
    public sealed record AdminEventRow(
        Guid EventId,
        Guid EndpointId,
        string Slug,
        string SourceLabel,
        EventRoute Route,
        float? Score,
        DateTimeOffset ReceivedAt);

    public List<Endpoint> Endpoints { get; private set; } = [];
    public List<AdminEventRow> RecentEvents { get; private set; } = [];
    public int ActiveEndpointsCount { get; private set; }
    public int Last24hIngested { get; private set; }
    public int Last24hForwarded { get; private set; }
    public int Last24hQuarantined { get; private set; }
    public int Last24hFailedDeliveries { get; private set; }
    public string? CreatedIngestUrl { get; private set; }
    public string? CreatedFeedUrl { get; private set; }
    public string? StatusMessage { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        Endpoints = await db.Endpoints.AsNoTracking()
            .OrderByDescending(e => e.CreatedAt)
            .Take(200)
            .ToListAsync(ct);

        ActiveEndpointsCount = Endpoints.Count(e => e.Status == EndpointStatus.Active);

        var since24h = DateTimeOffset.UtcNow.AddHours(-24);
        var statsRows = await db.Events.AsNoTracking()
            .Where(e => e.ReceivedAt >= since24h)
            .GroupBy(e => e.Route)
            .Select(g => new { Route = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        Last24hIngested = statsRows.Sum(s => s.Count);
        Last24hForwarded = statsRows.FirstOrDefault(s => s.Route == EventRoute.Forwarded)?.Count ?? 0;
        Last24hQuarantined = statsRows.FirstOrDefault(s => s.Route == EventRoute.Quarantined)?.Count ?? 0;

        Last24hFailedDeliveries = await db.OutboxJobs.AsNoTracking()
            .CountAsync(j => j.CreatedAt >= since24h && j.Status == OutboxStatus.Dlq, ct);

        var slugById = Endpoints.ToDictionary(e => e.Id, e => e.Slug);
        var rawEvents = await db.Events.AsNoTracking()
            .OrderByDescending(e => e.ReceivedAt)
            .Take(10)
            .ToListAsync(ct);

        RecentEvents = rawEvents.Select(ev => new AdminEventRow(
            ev.Id,
            ev.EndpointId,
            slugById.GetValueOrDefault(ev.EndpointId, ev.EndpointId.ToString("N")[..8]),
            ev.SourceLabel,
            ev.Route,
            ev.Score,
            ev.ReceivedAt)).ToList();
    }

    public async Task<IActionResult> OnPostCreateAsync(string? slug, string? preset, string? ruleText, CancellationToken ct)
    {
        var epId = Guid.CreateVersion7();
        var ingestToken = EndpointSessionService.GenerateOpaqueToken("ing");
        var manageToken = EndpointSessionService.GenerateOpaqueToken("mng");
        var feedToken = EndpointSessionService.GenerateOpaqueToken("fed");

        var parsedPreset = Enum.TryParse<SourcePreset>(preset, ignoreCase: true, out var p) ? p : SourcePreset.Generic;
        var finalRule = string.IsNullOrWhiteSpace(ruleText) ? "Did a payment over $100 fail?" : ruleText.Trim();
        if (finalRule.Length > 200)
        {
            finalRule = finalRule[..200];
        }

        var now = DateTimeOffset.UtcNow;
        var ep = new Endpoint
        {
            Id = epId,
            Slug = string.IsNullOrWhiteSpace(slug) ? $"local-{epId.ToString("N")[^6..]}" : slug.Trim(),
            IngestTokenHash = EndpointSessionService.ComputeSha256HexLower(ingestToken),
            ManageTokenHash = EndpointSessionService.ComputeSha256HexLower(manageToken),
            FeedTokenHash = EndpointSessionService.ComputeSha256HexLower(feedToken),
            Status = EndpointStatus.Active,
            SourcePreset = parsedPreset,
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

        CreatedIngestUrl = $"/in/{ingestToken}";
        CreatedFeedUrl = $"/feed/{feedToken}.json";
        StatusMessage = $"Created endpoint {ep.Slug}.";
        await OnGetAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostTogglePauseAsync(Guid endpointId, CancellationToken ct)
    {
        var ep = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == endpointId, ct);
        if (ep is null)
        {
            return NotFound();
        }

        ep.Status = ep.Status == EndpointStatus.Paused ? EndpointStatus.Active : EndpointStatus.Paused;
        await db.SaveChangesAsync(ct);
        StatusMessage = $"{ep.Slug} is now {ep.Status.ToString().ToLowerInvariant()}.";
        await OnGetAsync(ct);
        return Page();
    }
}
