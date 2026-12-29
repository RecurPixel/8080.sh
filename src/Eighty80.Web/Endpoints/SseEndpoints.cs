using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Eighty80.Application.Abstractions;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Eighty80.Web.Endpoints;

public static class SseEndpoints
{
    public static readonly TimeSpan ReconnectionInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);

    public static IEndpointRouteBuilder MapSseEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/e/{id:guid}/stream", HandleStreamAsync);
        return app;
    }

    private static async Task<IResult> HandleStreamAsync(
        Guid id,
        HttpContext httpContext,
        AppDbContext db,
        EndpointSessionService sessionService,
        IEventStreamBroadcaster broadcaster,
        IHostApplicationLifetime lifetime,
        CancellationToken ct)
    {
        if (!await sessionService.IsCookieAuthorizedAsync(httpContext, id, db, ct))
        {
            return Results.Unauthorized();
        }

        httpContext.Response.Headers["X-Accel-Buffering"] = "no";
        httpContext.Response.Headers["Cache-Control"] = "no-cache";

        Guid? lastEventId = null;
        if (httpContext.Request.Headers.TryGetValue("Last-Event-ID", out var rawLastId) &&
            Guid.TryParse(rawLastId.ToString().Trim(), out var parsedId))
        {
            lastEventId = parsedId;
        }

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        return TypedResults.ServerSentEvents(StreamAsync(id, lastEventId, db, broadcaster, linkedCts));
    }

    private static async IAsyncEnumerable<SseItem<string>> StreamAsync(
        Guid endpointId,
        Guid? lastEventId,
        AppDbContext db,
        IEventStreamBroadcaster broadcaster,
        CancellationTokenSource linkedCts,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var _ = linkedCts;
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token, ct);
        idleCts.CancelAfter(IdleTimeout);

        // Initial keepalive with explicit reconnection interval
        yield return new SseItem<string>("ok", eventType: "ping")
        {
            ReconnectionInterval = ReconnectionInterval
        };

        // Replay missed events if reconnecting with Last-Event-ID
        if (lastEventId.HasValue)
        {
            var missed = await db.Events.AsNoTracking()
                .Where(e => e.EndpointId == endpointId && e.Id.CompareTo(lastEventId.Value) > 0)
                .OrderBy(e => e.Id)
                .Take(50)
                .Select(e => new EventStreamMessage(
                    e.Id,
                    e.EndpointId,
                    e.SourceLabel,
                    e.Route,
                    e.Score,
                    e.ReceivedAt))
                .ToListAsync(idleCts.Token);

            foreach (var msg in missed)
            {
                yield return ToSseItem(msg);
            }
        }

        // Stream live events + 15s PeriodicTimer ping keepalives until 2m idle cap or disconnect
        await foreach (var sseItem in StreamLiveLoopAsync(endpointId, broadcaster, PingInterval, IdleTimeout, idleCts.Token))
        {
            yield return sseItem;
        }
    }

    public static async IAsyncEnumerable<SseItem<string>> StreamLiveLoopAsync(
        Guid endpointId,
        IEventStreamBroadcaster broadcaster,
        TimeSpan pingInterval,
        TimeSpan idleTimeout,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idleCts.CancelAfter(idleTimeout);

        using var pingTimer = new PeriodicTimer(pingInterval);
        var enumerator = broadcaster.SubscribeAsync(endpointId, idleCts.Token).GetAsyncEnumerator(idleCts.Token);

        Task<bool>? moveNextTask = null;
        Task<bool>? pingTask = null;

        try
        {
            moveNextTask = enumerator.MoveNextAsync().AsTask();
            pingTask = pingTimer.WaitForNextTickAsync(idleCts.Token).AsTask();

            while (!idleCts.Token.IsCancellationRequested)
            {
                var completed = await Task.WhenAny(moveNextTask, pingTask);

                if (completed == moveNextTask)
                {
                    bool hasItem;
                    try
                    {
                        hasItem = await moveNextTask;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    moveNextTask = null;
                    if (!hasItem)
                    {
                        break;
                    }

                    idleCts.CancelAfter(idleTimeout);
                    yield return ToSseItem(enumerator.Current);
                    moveNextTask = enumerator.MoveNextAsync().AsTask();
                }
                else
                {
                    bool ticked;
                    try
                    {
                        ticked = await pingTask;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    pingTask = null;
                    if (!ticked)
                    {
                        break;
                    }

                    yield return new SseItem<string>("ok", eventType: "ping");
                    pingTask = pingTimer.WaitForNextTickAsync(idleCts.Token).AsTask();
                }
            }
        }
        finally
        {
            await idleCts.CancelAsync();

            if (moveNextTask is not null)
            {
                try
                {
                    await moveNextTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (pingTask is not null)
            {
                try
                {
                    await pingTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            await enumerator.DisposeAsync();
        }
    }

    private static SseItem<string> ToSseItem(EventStreamMessage msg)
    {
        var json = JsonSerializer.Serialize(new
        {
            eventId = msg.EventId,
            endpointId = msg.EndpointId,
            sourceLabel = msg.SourceLabel,
            route = msg.Route.ToString().ToLowerInvariant(),
            score = msg.Score,
            receivedAt = msg.ReceivedAtUtc.ToUniversalTime().ToString("O")
        });

        return new SseItem<string>(json, eventType: "event")
        {
            EventId = msg.EventId.ToString("D"),
            ReconnectionInterval = ReconnectionInterval
        };
    }
}
