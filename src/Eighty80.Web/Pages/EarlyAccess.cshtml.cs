using Eighty80.Domain.Entities;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Eighty80.Web.Pages;

public sealed class EarlyAccessModel(
    AppDbContext db,
    EndpointSessionService sessionService) : PageModel
{
    public bool Submitted { get; private set; }
    public string? ConfirmedEmail { get; private set; }
    public int ClaimedEndpoints { get; private set; }
    public string? ErrorMessage { get; private set; }

    public void OnGet()
    {
    }

    public async Task<IActionResult> OnPostAsync([FromForm] string? email, CancellationToken ct)
    {
        var normalized = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) || !normalized.Contains('@') || normalized.Length > 254)
        {
            ErrorMessage = "Enter a valid email address.";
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
                PlanTier = "free",
                MonthlyQuota = 500,
                CreatedAt = DateTimeOffset.UtcNow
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

        Submitted = true;
        ConfirmedEmail = normalized;
        return Page();
    }
}
