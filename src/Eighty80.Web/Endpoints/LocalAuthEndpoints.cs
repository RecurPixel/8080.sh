using System.Security.Claims;
using Eighty80.Application.Options;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Endpoints;

public sealed record LoginRequest(string? Email, string? Password);

public static class LocalAuthEndpoints
{
    public static IEndpointRouteBuilder MapLocalAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/login", HandleLoginAsync).RequireRateLimiting("login");
        app.MapPost("/logout", HandleLogoutAsync);
        return app;
    }

    private static async Task<IResult> HandleLoginAsync(
        HttpContext httpContext,
        IOptions<EditionOptions> editionOptions,
        LocalAdminAuthService authService,
        IAntiforgery antiforgery,
        CancellationToken ct)
    {
        if (!editionOptions.Value.LocalAdminAuthEnabled)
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
            if (isForm)
            {
                return Results.Redirect("/login?error=invalid");
            }

            return Results.Unauthorized();
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.Name, authService.AdminEmail),
            new Claim(ClaimTypes.Email, authService.AdminEmail),
            new Claim(ClaimTypes.Role, "Admin")
        };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        await httpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            principal,
            new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7)
            });

        if (isForm)
        {
            return Results.Redirect("/admin/endpoints");
        }

        return Results.Ok(new { ok = true, email = authService.AdminEmail });
    }

    private static async Task HandleLogoutAsync(HttpContext httpContext, IAntiforgery antiforgery)
    {
        try
        {
            await antiforgery.ValidateRequestAsync(httpContext);
        }
        catch (AntiforgeryValidationException)
        {
            httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            await httpContext.Response.WriteAsJsonAsync(new { error = "Invalid antiforgery token." });
            return;
        }

        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        httpContext.Response.Redirect("/login");
    }
}
