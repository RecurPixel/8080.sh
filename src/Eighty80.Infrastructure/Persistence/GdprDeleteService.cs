using Eighty80.Application.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eighty80.Infrastructure.Persistence;

public sealed class GdprDeleteService(IServiceScopeFactory scopeFactory) : IGdprDeleteService
{
    public async Task<GdprDeleteResult> DeleteEndpointAsync(Guid endpointId, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var exists = await db.Endpoints.AsNoTracking().AnyAsync(e => e.Id == endpointId, ct);
        if (!exists)
        {
            await tx.RollbackAsync(ct);
            return new GdprDeleteResult(false, 0, 0);
        }

        var payloadsDeleted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             DELETE FROM event_payloads
             WHERE event_id IN (
                 SELECT id FROM events WHERE endpoint_id = {endpointId}
             );
             """,
            ct);

        var endpointsDeleted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM endpoints WHERE id = {endpointId};",
            ct);

        await tx.CommitAsync(ct);
        return new GdprDeleteResult(endpointsDeleted > 0, payloadsDeleted, endpointsDeleted);
    }

    public async Task<GdprDeleteResult> DeleteAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var exists = await db.Accounts.AsNoTracking().AnyAsync(a => a.Id == accountId, ct);
        if (!exists)
        {
            await tx.RollbackAsync(ct);
            return new GdprDeleteResult(false, 0, 0);
        }

        var payloadsDeleted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             DELETE FROM event_payloads
             WHERE event_id IN (
                 SELECT ev.id
                 FROM events ev
                 JOIN endpoints ep ON ep.id = ev.endpoint_id
                 WHERE ep.account_id = {accountId}
             );
             """,
            ct);

        var endpointsCount = await db.Endpoints.AsNoTracking()
            .CountAsync(e => e.AccountId == accountId, ct);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM accounts WHERE id = {accountId};",
            ct);

        await tx.CommitAsync(ct);
        return new GdprDeleteResult(true, payloadsDeleted, endpointsCount);
    }
}
