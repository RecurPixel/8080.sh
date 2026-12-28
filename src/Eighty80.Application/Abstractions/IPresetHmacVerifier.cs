using Eighty80.Domain.Enums;

namespace Eighty80.Application.Abstractions;

public interface IPresetHmacVerifier
{
    HmacVerificationResult Verify(HmacVerificationRequest request);
}

public sealed record HmacVerificationRequest(
    SourcePreset Preset,
    ReadOnlyMemory<byte> RawBody,
    string? Secret,
    IReadOnlyDictionary<string, string> Headers,
    DateTimeOffset NowUtc,
    int ReplayWindowSeconds = 300);

public sealed record HmacVerificationResult(
    bool IsValid,
    string? IdempotencyKey,
    string? Error,
    bool IsPing = false);
