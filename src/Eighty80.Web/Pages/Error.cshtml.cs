using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Eighty80.Web.Pages;

public sealed class ErrorModel : PageModel
{
    public int Code { get; private set; } = 500;
    public string Heading { get; private set; } = "Something went wrong";
    public string Message { get; private set; } = "An unexpected error occurred. Try again in a moment.";

    public void OnGet(int? code)
    {
        Code = code ?? 500;
        (Heading, Message) = Code switch
        {
            404 => ("Page not found", "The resource you requested does not exist or its token was rotated."),
            410 => ("Endpoint expired", "This anonymous endpoint has expired and is no longer accepting requests."),
            429 => ("Rate limit reached", "Too many requests. Back off briefly and retry."),
            _ => ("Server error", "An unexpected error occurred. Check /status for component health.")
        };
    }
}
