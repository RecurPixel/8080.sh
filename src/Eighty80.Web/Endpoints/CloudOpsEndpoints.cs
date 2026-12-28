using System.Security.Claims;
using Eighty80.Application.Options;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Endpoints;

public static class CloudOpsEndpoints
{
    public const string SchemeName = "CloudOps";
    public const string RoleName = "CloudOperator";

    public static IEndpointRouteBuilder MapCloudOpsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/ops/login", HandleLoginAsync).RequireRateLimiting("ops_login");
        app.MapPost("/ops/logout", HandleLogoutAsync);
        return app;
    }

    private static async Task<IResult> HandleLoginAsync(
        HttpContext httpContext,
        IOptions<EditionOptions> editionOptions,
        LocalAdminAuthService authService,
        IAntiforgery antiforgery,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        if (!editionOptions.Value.IsCloud || !authService.IsCloudOpsConfigured)
        {
            return Results.NotFound();
        }

        string? email = null;
        string? password = null;
        var isForm = httpContext.Request.HasFormContentType;

        if (isForm)
        {
            try
            {
                await antiforgery.ValidateRequestAsync(httpContext);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.BadRequest(new { error = "Invalid antiforgery token." });
            }

            var form = await httpContext.Request.ReadFormAsync(ct);
            email = form["email"].FirstOrDefault();
            password = form["password"].FirstOrDefault();
        }
        else
        {
            try
            {
                var body = await httpContext.Request.ReadFromJsonAsync<LoginRequest>(cancellationToken: ct);
                email = body?.Email;
                password = body?.Password;
            }
            catch
            {
                return Results.BadRequest(new { error = "Invalid login payload." });
            }
        }

        if (!authService.VerifyCredentials(email, password))
        {
            return isForm
                ? Results.Redirect("/ops/login?error=invalid")
                : Results.Unauthorized();
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.Name, authService.AdminEmail),
            new Claim(ClaimTypes.Email, authService.AdminEmail),
            new Claim(ClaimTypes.Role, RoleName)
        };
        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);

        await httpContext.SignInAsync(
            SchemeName,
            principal,
            new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = timeProvider.GetUtcNow().AddDays(7)
            });

        return isForm
            ? Results.Redirect("/ops")
            : Results.Ok(new { ok = true, email = authService.AdminEmail });
    }

    private static async Task<IResult> HandleLogoutAsync(
        HttpContext httpContext,
        IOptions<EditionOptions> editionOptions,
        LocalAdminAuthService authService,
        IAntiforgery antiforgery)
    {
        if (!editionOptions.Value.IsCloud || !authService.IsCloudOpsConfigured)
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

        await httpContext.SignOutAsync(SchemeName);
        return Results.Redirect("/ops/login");
    }
}
