using System.Security.Claims;
using Eighty80.Application.Options;
using Eighty80.Domain.Entities;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Endpoints;

public sealed record SignInRequest(string? Email);

public static class CloudAuthEndpoints
{
    public const string SentMessage = "Check your email for a 15-minute sign-in link.";

    public static IEndpointRouteBuilder MapCloudAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/signin", HandleSignInAsync).RequireRateLimiting("signin");
        app.MapGet("/auth/magic", HandleMagicLinkAsync);
        app.MapPost("/signout", HandleSignOutAsync);
        return app;
    }

    private static async Task<IResult> HandleSignInAsync(
        HttpContext httpContext,
        AppDbContext db,
        IOptions<EditionOptions> editionOptions,
        EndpointSessionService sessionService,
        CloudMagicLinkService magicLinkService,
        IMagicLinkEmailSender emailSender,
        IAntiforgery antiforgery,
        IConfiguration configuration,
        CancellationToken ct)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return Results.NotFound();
        }

        try
        {
            await antiforgery.ValidateRequestAsync(httpContext);
        }
        catch (AntiforgeryValidationException)
        {
            return Results.BadRequest(new { error = "Invalid antiforgery token." });
        }

        string? email = null;
        var isForm = httpContext.Request.HasFormContentType;
        if (isForm)
        {
            var form = await httpContext.Request.ReadFormAsync(ct);
            email = form["email"].FirstOrDefault();
        }
        else
        {
            try
            {
                var body = await httpContext.Request.ReadFromJsonAsync<SignInRequest>(cancellationToken: ct);
                email = body?.Email;
            }
            catch
            {
                return Results.BadRequest(new { error = "Invalid sign-in payload." });
            }
        }

        var normalized = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) || !normalized.Contains('@') || normalized.Length > 254)
        {
            return isForm
                ? Results.Redirect("/signin?error=email")
                : Results.BadRequest(new { error = "Enter a valid email address." });
        }

        Guid? claimEndpointId = null;
        var authorizedIds = await sessionService.GetAuthorizedEndpointIdsFromCookiesAsync(httpContext, db, ct);
        if (authorizedIds.Count > 0)
        {
            claimEndpointId = await db.Endpoints.AsNoTracking()
                .Where(e => authorizedIds.Contains(e.Id) && e.AccountId == null)
                .Select(e => (Guid?)e.Id)
                .FirstOrDefaultAsync(ct);
        }

        var token = magicLinkService.CreateToken(normalized, claimEndpointId);
        var magicUrl = CloudMagicLinkService.BuildMagicLinkUrl(
            httpContext.Request,
            token,
            configuration["EIGHTY80_PUBLIC_URL"]);

        await emailSender.SendMagicLinkAsync(normalized, magicUrl, ct);

        return isForm
            ? Results.Redirect("/signin?sent=1")
            : Results.Ok(new { ok = true, message = SentMessage });
    }

    private static async Task<IResult> HandleMagicLinkAsync(
        string? token,
        HttpContext httpContext,
        AppDbContext db,
        IOptions<EditionOptions> editionOptions,
        CloudMagicLinkService magicLinkService,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return Results.NotFound();
        }

        var payload = magicLinkService.ValidateToken(token);
        if (payload is null)
        {
            return Results.Redirect("/signin?error=invalid");
        }

        var now = timeProvider.GetUtcNow();
        var account = await db.Accounts
            .SingleOrDefaultAsync(a => a.Email.ToLower() == payload.Email, ct);

        if (account is null)
        {
            account = new Account
            {
                Id = Guid.CreateVersion7(),
                Email = payload.Email,
                PlanTier = "free",
                MonthlyQuota = 500,
                CreatedAt = now
            };
            db.Accounts.Add(account);
            await db.SaveChangesAsync(ct);
        }

        if (payload.ClaimEndpointId.HasValue)
        {
            await db.Endpoints
                .Where(e => e.Id == payload.ClaimEndpointId.Value && e.AccountId == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.AccountId, account.Id)
                    .SetProperty(e => e.ExpiresAt, (DateTimeOffset?)null),
                    ct);
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.Name, account.Email),
            new Claim(ClaimTypes.Email, account.Email),
            new Claim(ClaimTypes.Role, CloudMagicLinkService.CloudUserRole),
            new Claim(CloudMagicLinkService.AccountIdClaimType, account.Id.ToString("D"))
        };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        await httpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            principal,
            new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = now.AddDays(30)
            });

        return Results.Redirect("/my/endpoints");
    }

    private static async Task<IResult> HandleSignOutAsync(
        HttpContext httpContext,
        IOptions<EditionOptions> editionOptions,
        IAntiforgery antiforgery)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return Results.NotFound();
        }

        try
        {
            await antiforgery.ValidateRequestAsync(httpContext);
        }
        catch (AntiforgeryValidationException)
        {
            return Results.BadRequest(new { error = "Invalid antiforgery token." });
        }

        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect("/");
    }
}
