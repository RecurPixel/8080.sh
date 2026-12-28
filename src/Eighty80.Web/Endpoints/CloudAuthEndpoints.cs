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

public sealed record SignInRequest(string? Email, string? TurnstileToken = null);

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
        IOptions<CloudAbuseOptions> abuseOptions,
        EndpointSessionService sessionService,
        CloudMagicLinkService magicLinkService,
        IMagicLinkEmailSender emailSender,
        TurnstileValidator turnstile,
        IAntiforgery antiforgery,
        IConfiguration configuration,
        TimeProvider timeProvider,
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
        string? turnstileToken = null;
        var isForm = httpContext.Request.HasFormContentType;
        if (isForm)
        {
            var form = await httpContext.Request.ReadFormAsync(ct);
            email = form["email"].FirstOrDefault();
            turnstileToken = form["cf-turnstile-response"].FirstOrDefault();
        }
        else
        {
            try
            {
                var body = await httpContext.Request.ReadFromJsonAsync<SignInRequest>(cancellationToken: ct);
                email = body?.Email;
                turnstileToken = body?.TurnstileToken;
            }
            catch
            {
                return Results.BadRequest(new { error = "Invalid sign-in payload." });
            }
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

        var skipTurnstileForInlineClaim = isForm && claimEndpointId.HasValue && string.IsNullOrWhiteSpace(turnstileToken);
        if (!skipTurnstileForInlineClaim)
        {
            var tv = await turnstile.ValidateAsync(
                turnstileToken,
                httpContext.Connection.RemoteIpAddress?.ToString(),
                ct,
                expectedAction: "signin");
            if (!tv.IsValid)
            {
                return isForm
                    ? Results.Redirect("/signin?error=challenge")
                    : Results.BadRequest(new { error = tv.Error ?? "Verification challenge failed." });
            }
        }

        var normalized = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) || !normalized.Contains('@') || normalized.Length > 254)
        {
            return isForm
                ? Results.Redirect("/signin?error=email")
                : Results.BadRequest(new { error = "Enter a valid email address." });
        }

        var now = timeProvider.GetUtcNow();
        if (!await CloudMagicLinkService.CanRegisterOrSignInAsync(db, normalized, abuseOptions.Value, now, ct))
        {
            return isForm
                ? Results.Redirect("/signin?error=batch_full")
                : Results.Json(new { error = CloudMagicLinkService.BatchFullMessage }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var gate = magicLinkService.TryReserveEmailSend(normalized);
        if (gate == MagicLinkSendGate.DailyCapReached)
        {
            return isForm
                ? Results.Redirect("/signin?error=capacity")
                : Results.Json(new { error = CloudMagicLinkService.DailyEmailCapMessage }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (gate == MagicLinkSendGate.Allowed)
        {
            var token = magicLinkService.CreateToken(normalized, claimEndpointId);
            var magicUrl = CloudMagicLinkService.BuildMagicLinkUrl(
                httpContext.Request,
                token,
                configuration["EIGHTY80_PUBLIC_URL"]);

            await emailSender.SendMagicLinkAsync(normalized, magicUrl, ct);
        }

        return isForm
            ? Results.Redirect("/signin?sent=1")
            : Results.Ok(new { ok = true, message = SentMessage });
    }

    private static async Task<IResult> HandleMagicLinkAsync(
        string? token,
        HttpContext httpContext,
        AppDbContext db,
        IOptions<EditionOptions> editionOptions,
        IOptions<CloudAbuseOptions> abuseOptions,
        CloudMagicLinkService magicLinkService,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        if (!editionOptions.Value.IsCloud)
        {
            return Results.NotFound();
        }

        var payload = magicLinkService.TryConsumeToken(token);
        if (payload is null)
        {
            return Results.Redirect("/signin?error=invalid");
        }

        var now = timeProvider.GetUtcNow();
        var account = await db.Accounts
            .SingleOrDefaultAsync(a => a.Email.ToLower() == payload.Email, ct);

        if (account is null)
        {
            if (!await CloudMagicLinkService.CanRegisterOrSignInAsync(db, payload.Email, abuseOptions.Value, now, ct))
            {
                return Results.Redirect("/signin?error=batch_full");
            }

            account = new Account
            {
                Id = Guid.CreateVersion7(),
                Email = payload.Email,
                PlanTier = string.IsNullOrWhiteSpace(abuseOptions.Value.NewAccountPlan) ? "free" : abuseOptions.Value.NewAccountPlan.Trim(),
                MonthlyQuota = abuseOptions.Value.NewAccountQuota > 0 ? abuseOptions.Value.NewAccountQuota : 500,
                CreatedAt = now
            };
            db.Accounts.Add(account);
            await db.SaveChangesAsync(ct);
        }

        var claimedEndpointId = (Guid?)null;
        if (payload.ClaimEndpointId.HasValue)
        {
            var claimedRows = await db.Endpoints
                .Where(e => e.Id == payload.ClaimEndpointId.Value && e.AccountId == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.AccountId, account.Id)
                    .SetProperty(e => e.ExpiresAt, (DateTimeOffset?)null),
                    ct);
            if (claimedRows > 0)
            {
                claimedEndpointId = payload.ClaimEndpointId.Value;
            }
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

        return claimedEndpointId.HasValue
            ? Results.Redirect($"/e/{claimedEndpointId.Value:D}?saved=1")
            : Results.Redirect("/my/endpoints");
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
