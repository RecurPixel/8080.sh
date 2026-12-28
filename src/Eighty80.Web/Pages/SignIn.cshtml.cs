using Eighty80.Application.Options;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Pages;

public sealed class SignInModel(IOptions<EditionOptions> editionOptions) : PageModel
{
    public bool Sent { get; private set; }
    public bool InvalidLink { get; private set; }
    public bool InvalidEmail { get; private set; }

    public IActionResult OnGet(string? sent, string? error)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return NotFound();
        }

        Sent = sent == "1";
        InvalidLink = string.Equals(error, "invalid", StringComparison.OrdinalIgnoreCase);
        InvalidEmail = string.Equals(error, "email", StringComparison.OrdinalIgnoreCase);
        return Page();
    }
}
