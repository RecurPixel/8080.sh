using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Eighty80.Application.Abstractions;

namespace Eighty80.Infrastructure.Streaming;

/// <summary>
/// In-process per-endpoint bounded Channel fan-out for live .NET 10 SSE updates.
/// </summary>
public sealed class EventStreamBroadcaster : IEventStreamBroadcaster
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<EventStreamMessage>>> _subscribers = new();

    public void Publish(EventStreamMessage message)
    {
        if (!_subscribers.TryGetValue(message.EndpointId, out var channels))
        {
            return;
        }

        foreach (var ch in channels.Values)
        {
            ch.Writer.TryWrite(message);
        }
    }

    public async IAsyncEnumerable<EventStreamMessage> SubscribeAsync(
        Guid endpointId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var subId = Guid.NewGuid();
        var channel = Channel.CreateBounded<EventStreamMessage>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        var endpointSubs = _subscribers.GetOrAdd(endpointId, _ => new ConcurrentDictionary<Guid, Channel<EventStreamMessage>>());
        endpointSubs[subId] = channel;

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(ct))
            {
                yield return item;
            }
        }
        finally
        {
            endpointSubs.TryRemove(subId, out _);
            if (endpointSubs.IsEmpty)
            {
                _subscribers.TryRemove(endpointId, out _);
            }

            channel.Writer.TryComplete();
        }
    }
}
