using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.Web.Pages.Admin;

[Authorize(Policy = "Admin")]
public sealed class AdminEndpointsModel(
    AppDbContext db,
    IOptions<EditionOptions> editionOptions) : PageModel
{
    public List<Endpoint> Endpoints { get; private set; } = [];
    public string? CreatedIngestUrl { get; private set; }
    public string? CreatedFeedUrl { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        Endpoints = await db.Endpoints.AsNoTracking()
            .OrderByDescending(e => e.CreatedAt)
            .Take(200)
            .ToListAsync(ct);
    }

    public async Task<IActionResult> OnPostCreateAsync(string? slug, string? preset, string? ruleText, CancellationToken ct)
    {
        var epId = Guid.CreateVersion7();
        var ingestToken = EndpointSessionService.GenerateOpaqueToken("ing");
        var manageToken = EndpointSessionService.GenerateOpaqueToken("mng");
        var feedToken = EndpointSessionService.GenerateOpaqueToken("fed");

        var parsedPreset = Enum.TryParse<SourcePreset>(preset, ignoreCase: true, out var p) ? p : SourcePreset.Generic;
        var finalRule = string.IsNullOrWhiteSpace(ruleText) ? "type != ping" : ruleText.Trim();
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
            AiProvider = editionOptions.Value.IsCloud ? "default" : "rules",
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
            RuleMode = editionOptions.Value.IsCloud ? "ai_bool" : "deterministic_path",
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);

        CreatedIngestUrl = $"/in/{ingestToken}";
        CreatedFeedUrl = $"/feed/{feedToken}.json";
        await OnGetAsync(ct);
        return Page();
    }
}
