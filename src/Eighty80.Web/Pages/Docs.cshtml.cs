using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Eighty80.Web.Pages;

public sealed class DocsModel : PageModel
{
    public sealed record DocEntry(string Key, string Label, string Title, string Summary, string HeaderSpec, string SigningSpec, string CurlExample);

    public static readonly DocEntry[] Sources =
    [
        new("stripe", "Stripe", "Stripe Webhooks", "Verified on raw bytes before JSON parsing. Accepts multiple v1= signatures for 7-day key rotation.", "Stripe-Signature: t=<unix>,v1=<hex>", "{t}.{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 whsec_ (do not base64-decode) · 300s window", "curl -X POST https://<host>/in/<token> -H 'Stripe-Signature: t=...,v1=...' -d '{...}'"),
        new("github", "GitHub", "GitHub Webhooks", "Signed ping events return 200 OK pong without consuming quota or firing alerts.", "X-Hub-Signature-256: sha256=<hex> · X-GitHub-Delivery", "{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 secret", "curl -X POST https://<host>/in/<token> -H 'X-Hub-Signature-256: sha256=...' -H 'X-GitHub-Delivery: ...' -d '{...}'"),
        new("sentry", "Sentry", "Sentry Webhooks", "Sentry-Hook-Timestamp is intentionally excluded from the signing input per Sentry spec.", "Sentry-Hook-Signature: <hex> · Request-ID", "{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 Client Secret", "curl -X POST https://<host>/in/<token> -H 'Sentry-Hook-Signature: ...' -d '{...}'"),
        new("paddle", "Paddle v2", "Paddle v2 Webhooks", "Uses semicolon header pairs and colon signing delimiter.", "Paddle-Signature: ts=<unix>;h1=<hex>", "{ts}:{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 pdl_ntfset_ · 300s default window", "curl -X POST https://<host>/in/<token> -H 'Paddle-Signature: ts=...;h1=...' -d '{...}'"),
        new("stdwebhooks", "Standard Webhooks / Svix", "Standard Webhooks & Svix", "Supports webhook-* and svix-* headers and space-delimited multi-v1 rotation.", "webhook-signature / svix-signature: v1,<b64> · webhook-id · webhook-timestamp", "{msg_id}.{ts}.{rawBody} · HMAC-SHA256 Base64 · strip whsec_ prefix and Base64-decode secret · 300s window", "curl -X POST https://<host>/in/<token> -H 'webhook-id: msg_1' -H 'webhook-timestamp: ...' -H 'webhook-signature: v1,...' -d '{...}'"),
        new("notify", "RecurPixel.Notify", "RecurPixel.Notify v0.4 Webhooks", "Native interop with RecurPixel.Notify outbound HMAC signing and delivery IDs.", "X-Notify-Signature: v1=<hex> · X-Notify-Timestamp · X-Notify-Delivery-Id", "{ts}.{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 secret · 300s window", "curl -X POST https://<host>/in/<token> -H 'X-Notify-Signature: v1=...' -H 'X-Notify-Timestamp: ...' -d '{...}'"),
        new("feed", "JSON Feed 1.1", "Private JSON Feed 1.1", "Read matched events in any feed reader with weak ETag caching and 304 Not Modified.", "GET /feed/{feedToken}.json · If-None-Match: W/\"...\"", "Content-Type: application/feed+json; charset=utf-8 · Cache-Control: private, must-revalidate · <100 KB cap", "curl -i https://<host>/feed/<feed_token>.json")
    ];

    public string ActiveSource { get; private set; } = "stripe";
    public string Title { get; private set; } = string.Empty;
    public string Summary { get; private set; } = string.Empty;
    public string HeaderSpec { get; private set; } = string.Empty;
    public string SigningSpec { get; private set; } = string.Empty;
    public string CurlExample { get; private set; } = string.Empty;

    public void OnGet(string? source)
    {
        var key = string.IsNullOrWhiteSpace(source) ? "stripe" : source.Trim().ToLowerInvariant();
        var match = Sources.FirstOrDefault(s => s.Key == key) ?? Sources[0];
        ActiveSource = match.Key;
        Title = match.Title;
        Summary = match.Summary;
        HeaderSpec = match.HeaderSpec;
        SigningSpec = match.SigningSpec;
        CurlExample = match.CurlExample;
    }
}
