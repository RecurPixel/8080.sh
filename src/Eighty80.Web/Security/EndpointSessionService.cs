using System.Security.Cryptography;
using System.Text;
using Eighty80.Application.Options;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Security;

public sealed class EndpointSessionService(
    IDataProtectionProvider dataProtectionProvider,
    IOptions<EditionOptions> editionOptions)
{
    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector("eighty80-endpoint-session-v1");

    public static string GetCookieName(HttpRequest request, Guid endpointId) =>
        request.IsHttps ? $"__Secure-ep_{endpointId:D}" : $"ep_{endpointId:D}";

    public static string ComputeSha256HexLower(string value)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(value), hash);
        return Convert.ToHexStringLower(hash);
    }

    public static string GenerateOpaqueToken(string prefix)
    {
        Span<byte> random = stackalloc byte[24];
        RandomNumberGenerator.Fill(random);
        var b64Url = Convert.ToBase64String(random)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        return $"{prefix}_{b64Url}";
    }

    public static bool FixedTimeHashEquals(string expectedHex, string candidateHex)
    {
        var a = Encoding.UTF8.GetBytes(expectedHex);
        var b = Encoding.UTF8.GetBytes(candidateHex);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public void IssueSessionCookie(HttpContext context, Guid endpointId, string manageTokenHash)
    {
        var payload = $"{endpointId:D}:{manageTokenHash}";
        var protectedValue = _protector.Protect(payload);
        var cookieName = GetCookieName(context.Request, endpointId);

        context.Response.Cookies.Append(cookieName, protectedValue, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            Path = "/",
            IsEssential = true,
            MaxAge = TimeSpan.FromDays(7)
        });
    }

    public void ClearSessionCookie(HttpContext context, Guid endpointId)
    {
        context.Response.Cookies.Delete(GetCookieName(context.Request, endpointId), new CookieOptions
        {
            Path = "/",
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps
        });
    }

    private static string GetOneTimeTokensCookieName(Guid endpointId) => $"ep_once_{endpointId:D}";

    public void IssueOneTimeTokensCookie(HttpContext context, Guid endpointId, string ingestToken, string feedToken)
    {
        var payload = $"{ingestToken}\n{feedToken}";
        var protectedValue = _protector.Protect(payload);
        context.Response.Cookies.Append(GetOneTimeTokensCookieName(endpointId), protectedValue, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            Path = $"/e/{endpointId:D}",
            IsEssential = true,
            MaxAge = TimeSpan.FromMinutes(5)
        });
    }

    public (string? IngestToken, string? FeedToken) ConsumeOneTimeTokensCookie(HttpContext context, Guid endpointId)
    {
        var name = GetOneTimeTokensCookieName(endpointId);
        if (!context.Request.Cookies.TryGetValue(name, out var raw) || string.IsNullOrEmpty(raw))
        {
            return (null, null);
        }

        context.Response.Cookies.Delete(name, new CookieOptions
        {
            Path = $"/e/{endpointId:D}",
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps
        });

        try
        {
            var parts = _protector.Unprotect(raw).Split('\n', 2);
            return parts.Length == 2 ? (parts[0], parts[1]) : (null, null);
        }
        catch (CryptographicException)
        {
            return (null, null);
        }
    }

    public async Task<bool> IsCookieAuthorizedAsync(
        HttpContext context,
        Guid endpointId,
        AppDbContext db,
        CancellationToken ct = default)
    {
        // In SelfHosted edition, authenticated local Admin can open any /e/{id}* page directly.
        if (editionOptions.Value.IsSelfHosted &&
            context.User.Identity?.IsAuthenticated == true &&
            context.User.IsInRole("Admin"))
        {
            return true;
        }

        // In Cloud edition, an authenticated CloudUser can access endpoints owned by their account.
        if (editionOptions.Value.IsCloud &&
            CloudMagicLinkService.TryGetAccountId(context.User, out var cloudAccountId))
        {
            var ownsEndpoint = await db.Endpoints.AsNoTracking()
                .AnyAsync(e => e.Id == endpointId && e.AccountId == cloudAccountId, ct);
            if (ownsEndpoint)
            {
                return true;
            }
        }

        var cookieName = GetCookieName(context.Request, endpointId);
        if (!context.Request.Cookies.TryGetValue(cookieName, out var rawCookie) || string.IsNullOrEmpty(rawCookie))
        {
            return false;
        }

        string unprotected;
        try
        {
            unprotected = _protector.Unprotect(rawCookie);
        }
        catch (CryptographicException)
        {
            return false;
        }

        var parts = unprotected.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParse(parts[0], out var cookieEndpointId) || cookieEndpointId != endpointId)
        {
            return false;
        }

        var dbHash = await db.Endpoints.AsNoTracking()
            .Where(e => e.Id == endpointId)
            .Select(e => e.ManageTokenHash)
            .SingleOrDefaultAsync(ct);

        if (dbHash is null)
        {
            return false;
        }

        return FixedTimeHashEquals(dbHash, parts[1]);
    }

    public async Task<bool> IsApiAuthorizedAsync(
        HttpContext context,
        Guid endpointId,
        AppDbContext db,
        CancellationToken ct = default)
    {
        if (context.User.Identity?.IsAuthenticated == true && context.User.IsInRole("Admin"))
        {
            return true;
        }

        if (await IsCookieAuthorizedAsync(context, endpointId, db, ct))
        {
            return true;
        }

        string? rawToken = null;
        if (context.Request.Headers.TryGetValue("X-Manage-Token", out var headerVal) &&
            !string.IsNullOrWhiteSpace(headerVal))
        {
            rawToken = headerVal.ToString().Trim();
        }
        else if (context.Request.Headers.TryGetValue("Authorization", out var authVal))
        {
            var authStr = authVal.ToString();
            if (authStr.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                rawToken = authStr[7..].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return false;
        }

        var candidateHash = ComputeSha256HexLower(rawToken);
        var dbHash = await db.Endpoints.AsNoTracking()
            .Where(e => e.Id == endpointId)
            .Select(e => e.ManageTokenHash)
            .SingleOrDefaultAsync(ct);

        return dbHash is not null && FixedTimeHashEquals(dbHash, candidateHash);
    }

    public async Task<List<Guid>> GetAuthorizedEndpointIdsFromCookiesAsync(
        HttpContext context,
        AppDbContext db,
        CancellationToken ct = default)
    {
        var ids = new List<Guid>();
        foreach (var (name, value) in context.Request.Cookies)
        {
            string? guidStr = null;
            if (name.StartsWith("__Secure-ep_", StringComparison.Ordinal))
            {
                guidStr = name["__Secure-ep_".Length..];
            }
            else if (name.StartsWith("ep_", StringComparison.Ordinal))
            {
                guidStr = name["ep_".Length..];
            }

            if (guidStr is null || !Guid.TryParse(guidStr, out var epId) || string.IsNullOrEmpty(value))
            {
                continue;
            }

            try
            {
                var unprotected = _protector.Unprotect(value);
                var parts = unprotected.Split(':', 2);
                if (parts.Length != 2 || !Guid.TryParse(parts[0], out var parsedId) || parsedId != epId)
                {
                    continue;
                }

                var dbHash = await db.Endpoints.AsNoTracking()
                    .Where(e => e.Id == epId)
                    .Select(e => e.ManageTokenHash)
                    .SingleOrDefaultAsync(ct);

                if (dbHash is not null && FixedTimeHashEquals(dbHash, parts[1]))
                {
                    ids.Add(epId);
                }
            }
            catch (CryptographicException)
            {
                // Ignore invalid or expired cookies
            }
        }

        return ids;
    }
}
