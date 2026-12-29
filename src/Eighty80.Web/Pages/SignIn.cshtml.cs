using Eighty80.Application.Options;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Pages;

public sealed class SignInModel(
    IOptions<EditionOptions> editionOptions,
    TurnstileOptions turnstileOptions) : PageModel
{
    public bool Sent { get; private set; }
    public bool InvalidLink { get; private set; }
    public bool InvalidEmail { get; private set; }
    public bool ChallengeError { get; private set; }
    public bool BatchFullError { get; private set; }
    public bool DailyCapError { get; private set; }
    public bool TurnstileEnabled => !string.IsNullOrWhiteSpace(turnstileOptions.SiteKey) && !string.IsNullOrWhiteSpace(turnstileOptions.SecretKey);
    public string? TurnstileSiteKey => turnstileOptions.SiteKey;

    public IActionResult OnGet(string? sent, string? error, string? returnUrl)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return NotFound();
        }

        if (CloudMagicLinkService.TryGetAccountId(User, out _))
        {
            var target = !string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)
                ? returnUrl
                : "/my/endpoints";
            return Redirect(target);
        }

        Sent = sent == "1";
        InvalidLink = string.Equals(error, "invalid", StringComparison.OrdinalIgnoreCase);
        InvalidEmail = string.Equals(error, "email", StringComparison.OrdinalIgnoreCase);
        ChallengeError = string.Equals(error, "challenge", StringComparison.OrdinalIgnoreCase);
        BatchFullError = string.Equals(error, "batch_full", StringComparison.OrdinalIgnoreCase);
        DailyCapError = string.Equals(error, "capacity", StringComparison.OrdinalIgnoreCase);
        return Page();
    }
}
