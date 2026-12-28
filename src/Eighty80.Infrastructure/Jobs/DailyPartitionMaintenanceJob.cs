using Eighty80.Infrastructure.Persistence;
using Quartz;

namespace Eighty80.Infrastructure.Jobs;

[DisallowConcurrentExecution]
public sealed class DailyPartitionMaintenanceJob(DailyPartitionManager partitionManager) : IJob
{
    public static readonly JobKey Key = new("daily-partition-maintenance", "eighty80");

    public Task Execute(IJobExecutionContext context) =>
        partitionManager.MaintainPartitionsAsync(ct: context.CancellationToken);
}
