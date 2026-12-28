using Eighty80.Application.Options;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Pages;

public sealed class LoginModel(IOptions<EditionOptions> editionOptions) : PageModel
{
    public bool ShowInvalidError { get; private set; }

    public IActionResult OnGet(string? error)
    {
        if (!editionOptions.Value.LocalAdminAuthEnabled)
        {
            return NotFound();
        }

        ShowInvalidError = string.Equals(error, "invalid", StringComparison.OrdinalIgnoreCase);
        return Page();
    }
}
