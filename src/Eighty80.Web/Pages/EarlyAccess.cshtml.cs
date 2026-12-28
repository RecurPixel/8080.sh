using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Pages;

public sealed class EarlyAccessModel(
    AppDbContext db,
    EndpointSessionService sessionService,
    IOptions<EditionOptions> editionOptions,
    IOptions<CloudAbuseOptions> abuseOptions,
    CloudMagicLinkService magicLinkService,
    IMagicLinkEmailSender emailSender,
    TurnstileOptions turnstileOptions,
    TurnstileValidator turnstileValidator,
    TimeProvider timeProvider,
    IConfiguration configuration) : PageModel
{
    public bool Submitted { get; private set; }
    public bool MagicLinkSent { get; private set; }
    public string? MagicLinkNotice { get; private set; }
    public string? ConfirmedEmail { get; private set; }
    public int ClaimedEndpoints { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool TurnstileEnabled => editionOptions.Value.IsCloud &&
        !string.IsNullOrWhiteSpace(turnstileOptions.SiteKey) &&
        !string.IsNullOrWhiteSpace(turnstileOptions.SecretKey);
    public string? TurnstileSiteKey => turnstileOptions.SiteKey;

    public IActionResult OnGet()
    {
        if (!editionOptions.Value.IsCloud)
        {
            return NotFound();
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromForm] string? email, CancellationToken ct)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return NotFound();
        }

        if (editionOptions.Value.IsCloud)
        {
            var token = Request.Form["cf-turnstile-response"].FirstOrDefault();
            var tv = await turnstileValidator.ValidateAsync(
                token,
                HttpContext.Connection.RemoteIpAddress?.ToString(),
                ct,
                expectedAction: "early_access");
            if (!tv.IsValid)
            {
                ErrorMessage = tv.Error ?? "Verification challenge failed.";
                return Page();
            }
        }

        var normalized = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) || !normalized.Contains('@') || normalized.Length > 254)
        {
            ErrorMessage = "Enter a valid email address.";
            return Page();
        }

        var now = timeProvider.GetUtcNow();
        if (editionOptions.Value.IsCloud &&
            !await CloudMagicLinkService.CanRegisterOrSignInAsync(db, normalized, abuseOptions.Value, now, ct))
        {
            ErrorMessage = CloudMagicLinkService.BatchFullMessage;
            return Page();
        }

        // Upsert account case-insensitively (matches ux_accounts_email_lower)
        var account = await db.Accounts
            .SingleOrDefaultAsync(a => a.Email.ToLower() == normalized, ct);

        if (account is null)
        {
            account = new Account
            {
                Id = Guid.CreateVersion7(),
                Email = normalized,
                PlanTier = string.IsNullOrWhiteSpace(abuseOptions.Value.NewAccountPlan) ? "free" : abuseOptions.Value.NewAccountPlan.Trim(),
                MonthlyQuota = abuseOptions.Value.NewAccountQuota > 0 ? abuseOptions.Value.NewAccountQuota : 500,
                CreatedAt = now
            };
            db.Accounts.Add(account);
            await db.SaveChangesAsync(ct);
        }

        // Claim any active anonymous endpoint owned by a valid session cookie on this browser
        var authorizedIds = await sessionService.GetAuthorizedEndpointIdsFromCookiesAsync(HttpContext, db, ct);
        if (authorizedIds.Count > 0)
        {
            ClaimedEndpoints = await db.Endpoints
                .Where(e => authorizedIds.Contains(e.Id) && e.AccountId == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.AccountId, account.Id)
                    .SetProperty(e => e.ExpiresAt, (DateTimeOffset?)null),
                    ct);
        }

        if (editionOptions.Value.IsCloud)
        {
            var gate = magicLinkService.TryReserveEmailSend(normalized);
            if (gate == MagicLinkSendGate.Allowed)
            {
                var token = magicLinkService.CreateToken(normalized, null);
                var magicUrl = CloudMagicLinkService.BuildMagicLinkUrl(
                    HttpContext.Request,
                    token,
                    configuration["EIGHTY80_PUBLIC_URL"]);
                await emailSender.SendMagicLinkAsync(normalized, magicUrl, ct);
                MagicLinkSent = true;
            }
            else if (gate == MagicLinkSendGate.CooldownActive)
            {
                MagicLinkSent = true;
            }
            else
            {
                MagicLinkNotice = CloudMagicLinkService.DailyEmailCapMessage;
            }
        }

        Submitted = true;
        ConfirmedEmail = normalized;
        return Page();
    }
}
