namespace Eighty80.Application.Abstractions;

public sealed record GdprDeleteResult(bool Found, int PayloadsDeleted, int EndpointsDeleted);

public interface IGdprDeleteService
{
    Task<GdprDeleteResult> DeleteEndpointAsync(Guid endpointId, CancellationToken ct = default);

    Task<GdprDeleteResult> DeleteAccountAsync(Guid accountId, CancellationToken ct = default);
}
