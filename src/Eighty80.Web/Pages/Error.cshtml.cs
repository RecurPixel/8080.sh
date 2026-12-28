using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Eighty80.Web.Pages;

public sealed class ErrorModel : PageModel
{
    public int Code { get; private set; } = 500;
    public string StatusTag { get; private set; } = "DEGRADED";
    public string BadgeCssClass { get; private set; } = "route-badge-unscored";
    public string Heading { get; private set; } = "Our wire crossed—not yours.";
    public string Message { get; private set; } = "Something tripped on our side while handling that request. Give it a moment or check /status to see live component health.";
    public string? OriginalPath { get; private set; }

    public void OnGet(int? code)
    {
        Code = code ?? 500;

        var reExec = HttpContext.Features.Get<IStatusCodeReExecuteFeature>();
        var exc = HttpContext.Features.Get<IExceptionHandlerPathFeature>();
        var rawPath = reExec?.OriginalPath ?? exc?.Path;
        if (!string.IsNullOrWhiteSpace(rawPath) && !rawPath.StartsWith("/error", StringComparison.OrdinalIgnoreCase))
        {
            OriginalPath = rawPath;
        }

        (StatusTag, BadgeCssClass, Heading, Message) = Code switch
        {
            400 => (
                "QUARANTINED",
                "route-badge-quarantined",
                "That request didn't parse.",
                "Something in the request shape looked off, so we dropped it cleanly before it touched anything downstream."),
            401 => (
                "HELD",
                "route-badge-held",
                "Missing your key.",
                "This route requires a valid session or sign-in link. Head back to sign in or reopen your manage link."),
            403 => (
                "HELD",
                "route-badge-held",
                "Wrong badge for this door.",
                "You're signed in, just not with permission for this workspace. Switch accounts or return to your own dashboard."),
            404 => (
                "DROPPED",
                "route-badge-quarantined",
                "Nothing listening on this route.",
                "We checked every port—this page doesn't exist, moved, or isn't enabled on this edition. Don't worry, your webhooks are still safe."),
            410 => (
                "EXPIRED",
                "route-badge-review",
                "This 24h sandbox already packed up.",
                "Temporary anonymous endpoints clean themselves up after 24 hours. Spin up a fresh one or sign in to keep endpoints permanently."),
            429 => (
                "THROTTLED",
                "route-badge-review",
                "Easy there—burst limiter tripped.",
                "Too many requests arrived at once. Back off for a moment and retry—no rules or data were lost."),
            503 => (
                "DEGRADED",
                "route-badge-unscored",
                "Temporarily at capacity.",
                "We're briefly protecting upstream quotas or waiting for a dependency to catch up. Try again shortly or check /status."),
            _ => (
                "DEGRADED",
                "route-badge-unscored",
                "Our wire crossed—not yours.",
                "Something tripped on our side while handling that request. Give it a moment or check /status to see live component health.")
        };
    }
}
