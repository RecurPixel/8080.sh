using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Eighty80.Web.Pages;

public sealed class DesignModel(IWebHostEnvironment env) : PageModel
{
    public IActionResult OnGet()
    {
        if (!env.IsDevelopment() && !(User.Identity?.IsAuthenticated == true && User.IsInRole("Admin")))
        {
            return NotFound();
        }

        return Page();
    }
}
