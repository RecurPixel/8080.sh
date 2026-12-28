using Eighty80.Application.Abstractions;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Eighty80.Web.Endpoints;

public static class GdprEndpoints
{
    public static IEndpointRouteBuilder MapGdprEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapDelete("/api/v1/endpoints/{id:guid}", HandleDeleteEndpointAsync);
        app.MapDelete("/api/v1/account", HandleDeleteAccountAsync);
        return app;
    }

    private static async Task<IResult> HandleDeleteEndpointAsync(
        Guid id,
        HttpContext httpContext,
        AppDbContext db,
        EndpointSessionService sessionService,
        IGdprDeleteService gdprDeleteService,
        CancellationToken ct)
    {
        if (!await sessionService.IsApiAuthorizedAsync(httpContext, id, db, ct))
        {
            return Results.Unauthorized();
        }

        var result = await gdprDeleteService.DeleteEndpointAsync(id, ct);
        sessionService.ClearSessionCookie(httpContext, id);

        return result.Found ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> HandleDeleteAccountAsync(
        Guid? accountId,
        HttpContext httpContext,
        AppDbContext db,
        IGdprDeleteService gdprDeleteService,
        CancellationToken ct)
    {
        Guid? targetAccountId = null;

        if (httpContext.User.Identity?.IsAuthenticated == true && httpContext.User.IsInRole("Admin") && accountId.HasValue)
        {
            targetAccountId = accountId.Value;
        }
        else if (httpContext.Request.Headers.TryGetValue("X-Manage-Token", out var rawToken) &&
                 !string.IsNullOrWhiteSpace(rawToken))
        {
            var hash = EndpointSessionService.ComputeSha256HexLower(rawToken.ToString().Trim());
            targetAccountId = await db.Endpoints.AsNoTracking()
                .Where(e => e.ManageTokenHash == hash)
                .Select(e => e.AccountId)
                .SingleOrDefaultAsync(ct);
        }
        else
        {
            return Results.Unauthorized();
        }

        if (!targetAccountId.HasValue)
        {
            return Results.NotFound();
        }

        var result = await gdprDeleteService.DeleteAccountAsync(targetAccountId.Value, ct);
        return result.Found ? Results.NoContent() : Results.NotFound();
    }
}
