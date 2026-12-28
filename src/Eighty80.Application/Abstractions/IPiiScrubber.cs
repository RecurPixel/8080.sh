namespace Eighty80.Application.Abstractions;

public interface IPiiScrubber
{
    ScrubResult Scrub(string json);
}

public sealed record ScrubResult(string CleanedJson, bool WasTruncated, int RedactionCount);
