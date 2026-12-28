using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Outbox;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Endpoint = Eighty80.Domain.Entities.Endpoint;

namespace Eighty80.Web.Pages.Endpoints;

public sealed class EndpointSettingsModel(
    AppDbContext db,
    EndpointSessionService sessionService,
    ISecretProtector secretProtector,
    DestinationDispatcher dispatcher,
    IGdprDeleteService gdprDeleteService,
    IOptions<EditionOptions> editionOptions) : PageModel
{
    public bool NotFoundView { get; private set; }
    public bool UnauthorizedView { get; private set; }
    public Guid EndpointId { get; private set; }
    public Endpoint Endpoint { get; private set; } = null!;
    public List<Destination> Destinations { get; private set; } = [];
    public bool IsCloud => editionOptions.Value.IsCloud;
    public string? StatusMessage { get; private set; }
    public string? ErrorMessage { get; private set; }
    public string? RotatedTokenLabel { get; private set; }
    public string? RotatedTokenValue { get; private set; }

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

        await LoadAsync(id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostRotateTokenAsync(Guid id, string tokenKind, CancellationToken ct)
    {
        EndpointId = id;
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        var ep = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == id, ct);
        if (ep is null)
        {
            return NotFound();
        }

        switch (tokenKind)
        {
            case "ingest":
                var newIngest = EndpointSessionService.GenerateOpaqueToken("ing");
                ep.IngestTokenHash = EndpointSessionService.ComputeSha256HexLower(newIngest);
                RotatedTokenLabel = "New ingest URL (shown once)";
                RotatedTokenValue = $"/in/{newIngest}";
                break;
            case "feed":
                var newFeed = EndpointSessionService.GenerateOpaqueToken("fed");
                ep.FeedTokenHash = EndpointSessionService.ComputeSha256HexLower(newFeed);
                RotatedTokenLabel = "New JSON Feed URL (shown once)";
                RotatedTokenValue = $"/feed/{newFeed}.json";
                break;
            case "manage":
                var newManage = EndpointSessionService.GenerateOpaqueToken("mng");
                var newHash = EndpointSessionService.ComputeSha256HexLower(newManage);
                ep.ManageTokenHash = newHash;
                sessionService.IssueSessionCookie(HttpContext, id, newHash);
                RotatedTokenLabel = "New manage URL (shown once — old links invalidated)";
                RotatedTokenValue = $"/e/{id:D}#{newManage}";
                break;
            default:
                ErrorMessage = "Unknown token kind.";
                await LoadAsync(id, ct);
                return Page();
        }

        await db.SaveChangesAsync(ct);
        StatusMessage = $"Rotated {tokenKind} token.";
        await LoadAsync(id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostUpdateDetectionAsync(
        Guid id,
        string sourcePreset,
        float threshold,
        float reviewFloor,
        string aiProvider,
        string? aiModel,
        string? aiEndpointUrl,
        string? aiApiKey,
        string? hmacSecret,
        string? allowlistPaths,
        CancellationToken ct)
    {
        EndpointId = id;
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        if (threshold is < 0.05f or > 0.99f || reviewFloor < 0f || reviewFloor >= threshold)
        {
            ErrorMessage = "Threshold must be 0.05–0.99 and Review Floor must be >= 0 and < Threshold.";
            await LoadAsync(id, ct);
            return Page();
        }

        if (IsCloud && aiProvider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
        {
            ErrorMessage = "Ollama is disabled in Cloud edition.";
            await LoadAsync(id, ct);
            return Page();
        }

        var ep = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == id, ct);
        if (ep is null)
        {
            return NotFound();
        }

        if (Enum.TryParse<SourcePreset>(sourcePreset, ignoreCase: true, out var parsedPreset))
        {
            ep.SourcePreset = parsedPreset;
        }

        ep.Threshold = threshold;
        ep.ReviewFloor = reviewFloor;
        ep.AiProvider = string.IsNullOrWhiteSpace(aiProvider) ? "default" : aiProvider.Trim().ToLowerInvariant();
        ep.AiModel = string.IsNullOrWhiteSpace(aiModel) ? null : aiModel.Trim();
        ep.AiEndpointUrl = string.IsNullOrWhiteSpace(aiEndpointUrl) ? null : aiEndpointUrl.Trim();

        if (!string.IsNullOrWhiteSpace(aiApiKey))
        {
            ep.AiApiKeyEnc = secretProtector.ProtectString(aiApiKey.Trim(), "endpoints", ep.Id, "ai_api_key_enc");
        }

        if (!string.IsNullOrWhiteSpace(hmacSecret))
        {
            ep.HmacSecretEnc = secretProtector.ProtectString(hmacSecret.Trim(), "endpoints", ep.Id, "hmac_secret_enc");
        }

        if (allowlistPaths is not null)
        {
            var paths = allowlistPaths
                .Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            ep.AllowlistPaths = JsonSerializer.Serialize(paths);
        }

        await db.SaveChangesAsync(ct);
        StatusMessage = "Detection settings saved.";
        await LoadAsync(id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostToggleDestinationAsync(Guid id, Guid destinationId, bool enabled, CancellationToken ct)
    {
        EndpointId = id;
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        var dest = await db.Destinations.SingleOrDefaultAsync(d => d.Id == destinationId && d.EndpointId == id, ct);
        if (dest is null)
        {
            return NotFound();
        }

        dest.Enabled = enabled;
        if (enabled)
        {
            dest.ConsecutiveFailures = 0;
            dest.DisabledAt = null;
            dest.DisabledReason = null;
        }

        await db.SaveChangesAsync(ct);
        StatusMessage = enabled ? "Destination re-enabled." : "Destination paused.";
        await LoadAsync(id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteDestinationAsync(Guid id, Guid destinationId, CancellationToken ct)
    {
        EndpointId = id;
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        var dest = await db.Destinations.SingleOrDefaultAsync(d => d.Id == destinationId && d.EndpointId == id, ct);
        if (dest is not null)
        {
            db.Destinations.Remove(dest);
            await db.SaveChangesAsync(ct);
            StatusMessage = "Destination removed.";
        }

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

        var res = await dispatcher.DispatchAsync(dest, Guid.CreateVersion7(), AlertFormatter.FormatTestAlert(ep), ct);
        if (res.Success)
        {
            StatusMessage = $"Test delivered to {dest.Channel}.";
        }
        else
        {
            ErrorMessage = $"Test failed ({res.FailureKind}): {res.Error}";
        }

        await LoadAsync(id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostTogglePauseAsync(Guid id, CancellationToken ct)
    {
        EndpointId = id;
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        var ep = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == id, ct);
        if (ep is null)
        {
            return NotFound();
        }

        ep.Status = ep.Status == EndpointStatus.Paused ? EndpointStatus.Active : EndpointStatus.Paused;
        await db.SaveChangesAsync(ct);
        StatusMessage = ep.Status == EndpointStatus.Paused ? "Endpoint paused." : "Endpoint resumed.";
        await LoadAsync(id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteEndpointAsync(Guid id, CancellationToken ct)
    {
        EndpointId = id;
        if (!await sessionService.IsCookieAuthorizedAsync(HttpContext, id, db, ct))
        {
            return Unauthorized();
        }

        await gdprDeleteService.DeleteEndpointAsync(id, ct);

        sessionService.ClearSessionCookie(HttpContext, id);
        if (CloudMagicLinkService.TryGetAccountId(User, out _))
        {
            return Redirect("/my/endpoints");
        }

        if (User.IsInRole("Admin"))
        {
            return Redirect("/admin/endpoints");
        }

        return Redirect("/");
    }

    private async Task LoadAsync(Guid id, CancellationToken ct)
    {
        Endpoint = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == id, ct);
        Destinations = await db.Destinations.AsNoTracking()
            .Where(d => d.EndpointId == id)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
    }
}
