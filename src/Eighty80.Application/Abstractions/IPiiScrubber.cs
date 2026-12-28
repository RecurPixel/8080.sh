using Eighty80.Domain.Enums;

namespace Eighty80.Application.Abstractions;

public interface IPiiScrubber
{
    ScrubResult Scrub(string json);

    ScrubResult ExtractAndScrub(
        ReadOnlyMemory<byte> rawJsonUtf8,
        SourcePreset preset,
        IReadOnlyList<string>? allowlistPaths = null);
}

public sealed record ScrubResult(
    string CleanedJson,
    bool WasTruncated,
    int RedactionCount,
    string? ExtractedSourceLabel = null,
    string? ExtractedEventId = null);
