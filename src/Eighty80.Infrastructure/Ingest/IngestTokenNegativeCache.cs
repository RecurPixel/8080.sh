using Microsoft.Extensions.Caching.Memory;

namespace Eighty80.Infrastructure.Ingest;

/// <summary>
/// Dedicated bounded negative cache for unknown ingest token hashes (10s TTL, max 10,000 entries).
/// </summary>
public sealed class IngestTokenNegativeCache : IDisposable
{
    public const int DefaultSizeLimit = 10_000;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(10);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions
    {
        SizeLimit = DefaultSizeLimit
    });

    public bool IsKnownMissing(string tokenHash) =>
        _cache.TryGetValue(tokenHash, out _);

    public void MarkMissing(string tokenHash)
    {
        _cache.Set(tokenHash, true, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = DefaultTtl,
            Size = 1
        });
    }

    public void Dispose() => _cache.Dispose();
}
