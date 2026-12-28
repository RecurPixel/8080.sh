using Eighty80.Application.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Eighty80.Infrastructure.Outbox;

public sealed class BurstDigestHostedService(
    BurstFloodSummarizer summarizer,
    IOutboxEnqueuer outboxEnqueuer,
    IOptions<OutboxWorkerOptions> options,
    ILogger<BurstDigestHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.BurstDrainIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await DrainAndEnqueueAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    public async Task<int> DrainAndEnqueueAsync(CancellationToken ct = default)
    {
        var digests = summarizer.DrainSuppressed();
        foreach (var digest in digests)
        {
            try
            {
                var jobId = await outboxEnqueuer.EnqueueBurstDigestAsync(digest.EndpointId, ct: ct);
                summarizer.StoreDigest(jobId, digest);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to enqueue burst_digest job for endpoint {EndpointId} ({Suppressed} suppressed).",
                    digest.EndpointId,
                    digest.SuppressedCount);
            }
        }

        return digests.Count;
    }
}
