using Eighty80.Application.Options;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Pages.Ops;

public sealed class OpsLoginModel(
    IOptions<EditionOptions> editionOptions,
    LocalAdminAuthService authService) : PageModel
{
    public bool ShowInvalidError { get; private set; }

    public IActionResult OnGet(string? error)
    {
        if (!editionOptions.Value.IsCloud || !authService.IsCloudOpsConfigured)
        {
            return NotFound();
        }

        ShowInvalidError = string.Equals(error, "invalid", StringComparison.OrdinalIgnoreCase);
        return Page();
    }
}
