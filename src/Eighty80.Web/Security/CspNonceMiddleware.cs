using System.Security.Cryptography;

namespace Eighty80.Web.Security;

public sealed class CspNonceMiddleware(RequestDelegate next)
{
    public const string NonceItemKey = "CspNonce";

    public Task InvokeAsync(HttpContext context)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        context.Items[NonceItemKey] = nonce;

        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers["X-Content-Type-Options"] = "nosniff";

            var path = context.Request.Path;
            if (path.StartsWithSegments("/e") || path.StartsWithSegments("/feed"))
            {
                headers["Referrer-Policy"] = "no-referrer";
            }

            if (!path.StartsWithSegments("/admin/notify"))
            {
                var contentType = context.Response.ContentType;
                if (contentType is null || contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    headers["Content-Security-Policy"] =
                        "default-src 'self'; " +
                        $"script-src 'self' 'nonce-{nonce}' https://challenges.cloudflare.com; " +
                        "style-src 'self'; " +
                        "font-src 'self'; " +
                        "img-src 'self' data:; " +
                        "connect-src 'self'; " +
                        "frame-src https://challenges.cloudflare.com; " +
                        "object-src 'none'; " +
                        "base-uri 'self'; " +
                        "frame-ancestors 'none'";
                }
            }

            return Task.CompletedTask;
        });

        return next(context);
    }

    public static string GetNonce(HttpContext context) =>
        context.Items.TryGetValue(NonceItemKey, out var value) && value is string nonce
            ? nonce
            : string.Empty;
}
