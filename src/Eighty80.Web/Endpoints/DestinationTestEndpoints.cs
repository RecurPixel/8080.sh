using Eighty80.Infrastructure.Outbox;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Eighty80.Web.Endpoints;

public sealed record TestDestinationRequest(Guid? DestinationId = null);

public static class DestinationTestEndpoints
{
    public static IEndpointRouteBuilder MapDestinationTestEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/endpoints/{id:guid}/destinations/test", HandleTestAsync);
        return app;
    }

    private static async Task<IResult> HandleTestAsync(
        Guid id,
        TestDestinationRequest? request,
        HttpContext httpContext,
        EndpointSessionService sessionService,
        AppDbContext db,
        DestinationDispatcher dispatcher,
        CancellationToken ct)
    {
        if (!await sessionService.IsApiAuthorizedAsync(httpContext, id, db, ct))
        {
            return Results.Unauthorized();
        }

        var endpoint = await db.Endpoints.AsNoTracking()
            .SingleOrDefaultAsync(e => e.Id == id, ct);

        if (endpoint is null)
        {
            return Results.NotFound(new { error = "Endpoint not found." });
        }

        var query = db.Destinations.AsNoTracking()
            .Where(d => d.EndpointId == id);

        if (request?.DestinationId is { } destId)
        {
            query = query.Where(d => d.Id == destId);
        }
        else
        {
            query = query.Where(d => d.Enabled);
        }

        var destinations = await query.ToListAsync(ct);
        if (destinations.Count == 0)
        {
            return Results.NotFound(new { error = "No matching destinations found." });
        }

        var alert = AlertFormatter.FormatTestAlert(endpoint);
        var results = new List<object>(destinations.Count);
        var allSucceeded = true;

        foreach (var dest in destinations)
        {
            var deliveryId = Guid.CreateVersion7();
            var notifyResult = await dispatcher.DispatchAsync(dest, deliveryId, alert, ct);
            if (!notifyResult.Success)
            {
                allSucceeded = false;
            }

            results.Add(new
            {
                destinationId = dest.Id,
                channel = dest.Channel.ToString().ToLowerInvariant(),
                deliveryId,
                success = notifyResult.Success,
                statusCode = notifyResult.StatusCode,
                failureKind = notifyResult.FailureKind?.ToString(),
                error = notifyResult.Error
            });
        }

        return Results.Ok(new
        {
            endpointId = id,
            success = allSucceeded,
            results
        });
    }
}
