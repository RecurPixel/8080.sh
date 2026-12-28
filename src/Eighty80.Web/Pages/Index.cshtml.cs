using Eighty80.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Eighty80.Web.Pages;

public sealed class IndexModel(TurnstileOptions turnstileOptions) : PageModel
{
    public string? TurnstileSiteKey => turnstileOptions.SiteKey;
    public bool TurnstileEnabled => !string.IsNullOrWhiteSpace(turnstileOptions.SecretKey) && !string.IsNullOrWhiteSpace(turnstileOptions.SiteKey);

    public void OnGet()
    {
    }
}
