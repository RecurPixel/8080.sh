using Eighty80.Application.Options;
using Eighty80.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Eighty80.Infrastructure.Jobs;

public sealed class PartitionStartupHostedService(
    IServiceScopeFactory scopeFactory,
    DailyPartitionManager partitionManager,
    IOptions<EditionOptions> editionOptions,
    ILogger<PartitionStartupHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (editionOptions.Value.AutoMigrateOnBoot)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            logger.LogInformation("Applying EF Core migrations on startup ({Edition} edition).", editionOptions.Value.Mode);
            await db.Database.MigrateAsync(cancellationToken);
        }

        if (!await partitionManager.IsPartitionedTablePresentAsync(cancellationToken))
        {
            logger.LogWarning(
                "Partitioned table 'event_payloads' does not exist yet; skipping startup partition maintenance.");
            return;
        }

        await partitionManager.MaintainPartitionsAsync(ct: cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
