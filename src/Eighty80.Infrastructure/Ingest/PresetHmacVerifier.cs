using System.Security.Cryptography;
using System.Text;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Enums;

namespace Eighty80.Infrastructure.Ingest;

public sealed class PresetHmacVerifier : IPresetHmacVerifier
{
    private static readonly byte[] DotByte = [(byte)'.'];
    private static readonly byte[] ColonByte = [(byte)':'];

    public HmacVerificationResult Verify(HmacVerificationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.Preset switch
        {
            SourcePreset.Stripe => VerifyStripe(request),
            SourcePreset.GitHub => VerifyGitHub(request),
            SourcePreset.Sentry => VerifySentry(request),
            SourcePreset.Paddle => VerifyPaddle(request),
            SourcePreset.StdWebhooks => VerifyStdWebhooks(request),
            SourcePreset.Notify => VerifyNotify(request),
            SourcePreset.Generic => VerifyGeneric(request),
            _ => new HmacVerificationResult(false, null, $"Unsupported preset '{request.Preset}'.")
        };
    }

    private static HmacVerificationResult VerifyStripe(HmacVerificationRequest req)
    {
        if (string.IsNullOrEmpty(req.Secret))
        {
            return Fail("Stripe HMAC secret is not configured.");
        }

        if (!TryGetHeader(req.Headers, "Stripe-Signature", out var header) || string.IsNullOrWhiteSpace(header))
        {
            return Fail("Missing Stripe-Signature header.");
        }

        string? timestamp = null;
        var signatures = new List<string>(2);
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("t=", StringComparison.Ordinal))
            {
                timestamp = part[2..];
            }
            else if (part.StartsWith("v1=", StringComparison.Ordinal))
            {
                signatures.Add(part[3..]);
            }
        }

        if (!ValidateTimestamp(timestamp, req.NowUtc, req.ReplayWindowSeconds, out var tsError))
        {
            return Fail(tsError);
        }

        if (signatures.Count == 0)
        {
            return Fail("Stripe-Signature header missing v1= signature.");
        }

        // Stripe uses raw UTF-8 whsec_ bytes (DO NOT base64-decode).
        var secretBytes = Encoding.UTF8.GetBytes(req.Secret);
        var tsBytes = Encoding.UTF8.GetBytes(timestamp!);
        var expectedMac = ComputeHmac(secretBytes, tsBytes, DotByte, req.RawBody.Span);

        foreach (var sig in signatures)
        {
            if (FixedTimeEqualsHex(expectedMac, sig))
            {
                return new HmacVerificationResult(true, null, null);
            }
        }

        return Fail("Invalid Stripe webhook signature.");
    }

    private static HmacVerificationResult VerifyGitHub(HmacVerificationRequest req)
    {
        if (string.IsNullOrEmpty(req.Secret))
        {
            return Fail("GitHub HMAC secret is not configured.");
        }

        if (!TryGetHeader(req.Headers, "X-Hub-Signature-256", out var header) ||
            string.IsNullOrWhiteSpace(header) ||
            !header.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("Missing or malformed X-Hub-Signature-256 header.");
        }

        var secretBytes = Encoding.UTF8.GetBytes(req.Secret);
        var expectedMac = ComputeHmac(secretBytes, req.RawBody.Span);

        if (!FixedTimeEqualsHex(expectedMac, header.AsSpan(7)))
        {
            return Fail("Invalid GitHub webhook signature.");
        }

        TryGetHeader(req.Headers, "X-GitHub-Delivery", out var deliveryId);
        var isPing = TryGetHeader(req.Headers, "X-GitHub-Event", out var ghEvent) &&
                     ghEvent.Equals("ping", StringComparison.OrdinalIgnoreCase);

        return new HmacVerificationResult(true, NullIfWhiteSpace(deliveryId), null, IsPing: isPing);
    }

    private static HmacVerificationResult VerifySentry(HmacVerificationRequest req)
    {
        if (string.IsNullOrEmpty(req.Secret))
        {
            return Fail("Sentry HMAC secret is not configured.");
        }

        if (!TryGetHeader(req.Headers, "Sentry-Hook-Signature", out var header) || string.IsNullOrWhiteSpace(header))
        {
            return Fail("Missing Sentry-Hook-Signature header.");
        }

        // Sentry signs raw body ONLY — Sentry-Hook-Timestamp is NOT part of the signature.
        var secretBytes = Encoding.UTF8.GetBytes(req.Secret);
        var expectedMac = ComputeHmac(secretBytes, req.RawBody.Span);

        if (!FixedTimeEqualsHex(expectedMac, header.Trim()))
        {
            return Fail("Invalid Sentry webhook signature.");
        }

        TryGetHeader(req.Headers, "Request-ID", out var requestId);
        return new HmacVerificationResult(true, NullIfWhiteSpace(requestId), null);
    }

    private static HmacVerificationResult VerifyPaddle(HmacVerificationRequest req)
    {
        if (string.IsNullOrEmpty(req.Secret))
        {
            return Fail("Paddle HMAC secret is not configured.");
        }

        if (!TryGetHeader(req.Headers, "Paddle-Signature", out var header) || string.IsNullOrWhiteSpace(header))
        {
            return Fail("Missing Paddle-Signature header.");
        }

        string? timestamp = null;
        var signatures = new List<string>(2);
        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("ts=", StringComparison.Ordinal))
            {
                timestamp = part[3..];
            }
            else if (part.StartsWith("h1=", StringComparison.Ordinal))
            {
                signatures.Add(part[3..]);
            }
        }

        if (!ValidateTimestamp(timestamp, req.NowUtc, req.ReplayWindowSeconds, out var tsError))
        {
            return Fail(tsError);
        }

        if (signatures.Count == 0)
        {
            return Fail("Paddle-Signature header missing h1= signature.");
        }

        // Paddle v2 uses colon delimiter {ts}:{rawBody} and raw UTF-8 pdl_ntfset_ secret.
        var secretBytes = Encoding.UTF8.GetBytes(req.Secret);
        var tsBytes = Encoding.UTF8.GetBytes(timestamp!);
        var expectedMac = ComputeHmac(secretBytes, tsBytes, ColonByte, req.RawBody.Span);

        foreach (var sig in signatures)
        {
            if (FixedTimeEqualsHex(expectedMac, sig))
            {
                return new HmacVerificationResult(true, null, null);
            }
        }

        return Fail("Invalid Paddle webhook signature.");
    }

    private static HmacVerificationResult VerifyStdWebhooks(HmacVerificationRequest req)
    {
        if (string.IsNullOrEmpty(req.Secret))
        {
            return Fail("Standard Webhooks secret is not configured.");
        }

        var msgId = GetFirstHeader(req.Headers, "webhook-id", "svix-id");
        var timestamp = GetFirstHeader(req.Headers, "webhook-timestamp", "svix-timestamp");
        var sigHeader = GetFirstHeader(req.Headers, "webhook-signature", "svix-signature");

        if (string.IsNullOrWhiteSpace(msgId))
        {
            return Fail("Missing webhook-id / svix-id header.");
        }

        if (!ValidateTimestamp(timestamp, req.NowUtc, req.ReplayWindowSeconds, out var tsError))
        {
            return Fail(tsError);
        }

        if (string.IsNullOrWhiteSpace(sigHeader))
        {
            return Fail("Missing webhook-signature / svix-signature header.");
        }

        // Standard Webhooks / Svix strips whsec_ prefix and Base64-decodes the secret.
        var rawKey = req.Secret.StartsWith("whsec_", StringComparison.Ordinal)
            ? req.Secret[6..]
            : req.Secret;

        byte[] secretBytes;
        try
        {
            secretBytes = Convert.FromBase64String(rawKey);
        }
        catch (FormatException)
        {
            return Fail("Standard Webhooks secret is not valid Base64.");
        }

        var msgIdBytes = Encoding.UTF8.GetBytes(msgId);
        var tsBytes = Encoding.UTF8.GetBytes(timestamp!);
        var expectedMac = ComputeHmac(secretBytes, msgIdBytes, DotByte, tsBytes, DotByte, req.RawBody.Span);

        foreach (var token in sigHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!token.StartsWith("v1,", StringComparison.Ordinal))
            {
                continue;
            }

            if (FixedTimeEqualsBase64(expectedMac, token.AsSpan(3)))
            {
                return new HmacVerificationResult(true, msgId.Trim(), null);
            }
        }

        return Fail("Invalid Standard Webhooks signature.");
    }

    private static HmacVerificationResult VerifyNotify(HmacVerificationRequest req)
    {
        if (string.IsNullOrEmpty(req.Secret))
        {
            return Fail("Notify HMAC secret is not configured.");
        }

        if (!TryGetHeader(req.Headers, "X-Notify-Signature", out var sigHeader) ||
            string.IsNullOrWhiteSpace(sigHeader))
        {
            return Fail("Missing X-Notify-Signature header.");
        }

        TryGetHeader(req.Headers, "X-Notify-Timestamp", out var timestamp);
        if (!ValidateTimestamp(timestamp, req.NowUtc, req.ReplayWindowSeconds, out var tsError))
        {
            return Fail(tsError);
        }

        var sigValue = sigHeader.StartsWith("v1=", StringComparison.Ordinal)
            ? sigHeader.AsSpan(3)
            : ReadOnlySpan<char>.Empty;

        if (sigValue.IsEmpty)
        {
            return Fail("X-Notify-Signature header must use v1=<hex> format.");
        }

        var secretBytes = Encoding.UTF8.GetBytes(req.Secret);
        var tsBytes = Encoding.UTF8.GetBytes(timestamp!);
        var expectedMac = ComputeHmac(secretBytes, tsBytes, DotByte, req.RawBody.Span);

        if (!FixedTimeEqualsHex(expectedMac, sigValue))
        {
            return Fail("Invalid Notify webhook signature.");
        }

        TryGetHeader(req.Headers, "X-Notify-Delivery-Id", out var deliveryId);
        return new HmacVerificationResult(true, NullIfWhiteSpace(deliveryId), null);
    }

    private static HmacVerificationResult VerifyGeneric(HmacVerificationRequest req)
    {
        if (string.IsNullOrEmpty(req.Secret))
        {
            TryGetHeader(req.Headers, "Idempotency-Key", out var idemKey);
            return new HmacVerificationResult(true, NullIfWhiteSpace(idemKey), null);
        }

        if (TryGetHeader(req.Headers, "X-Notify-Signature", out _))
        {
            return VerifyNotify(req);
        }

        if (TryGetHeader(req.Headers, "X-Hub-Signature-256", out _))
        {
            return VerifyGitHub(req);
        }

        return Fail("Missing supported signature header for signed generic endpoint.");
    }

    private static byte[] ComputeHmac(byte[] key, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(body);
        return hmac.GetHashAndReset();
    }

    private static byte[] ComputeHmac(byte[] key, ReadOnlySpan<byte> part1, ReadOnlySpan<byte> sep, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(part1);
        hmac.AppendData(sep);
        hmac.AppendData(body);
        return hmac.GetHashAndReset();
    }

    private static byte[] ComputeHmac(
        byte[] key,
        ReadOnlySpan<byte> part1,
        ReadOnlySpan<byte> sep1,
        ReadOnlySpan<byte> part2,
        ReadOnlySpan<byte> sep2,
        ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(part1);
        hmac.AppendData(sep1);
        hmac.AppendData(part2);
        hmac.AppendData(sep2);
        hmac.AppendData(body);
        return hmac.GetHashAndReset();
    }

    private static bool FixedTimeEqualsHex(byte[] expectedMac, ReadOnlySpan<char> providedHex)
    {
        if (providedHex.Length != expectedMac.Length * 2)
        {
            return false;
        }

        Span<byte> providedBytes = stackalloc byte[32];
        try
        {
            if (!TryDecodeHex(providedHex, providedBytes))
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expectedMac, providedBytes);
    }

    private static bool TryDecodeHex(ReadOnlySpan<char> hex, Span<byte> destination)
    {
        if (hex.Length != destination.Length * 2)
        {
            return false;
        }

        for (var i = 0; i < destination.Length; i++)
        {
            var hi = HexVal(hex[i * 2]);
            var lo = HexVal(hex[i * 2 + 1]);
            if (hi < 0 || lo < 0)
            {
                return false;
            }

            destination[i] = (byte)((hi << 4) | lo);
        }

        return true;
    }

    private static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };

    private static bool FixedTimeEqualsBase64(byte[] expectedMac, ReadOnlySpan<char> providedB64)
    {
        Span<byte> providedBytes = stackalloc byte[64];
        if (!Convert.TryFromBase64Chars(providedB64, providedBytes, out var written) || written != expectedMac.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expectedMac, providedBytes[..written]);
    }

    private static bool ValidateTimestamp(
        string? rawTimestamp,
        DateTimeOffset nowUtc,
        int replayWindowSeconds,
        out string error)
    {
        if (string.IsNullOrWhiteSpace(rawTimestamp) || !long.TryParse(rawTimestamp, out var unixSeconds))
        {
            error = "Missing or invalid webhook timestamp.";
            return false;
        }

        var delta = Math.Abs(nowUtc.ToUnixTimeSeconds() - unixSeconds);
        if (delta > Math.Max(1, replayWindowSeconds))
        {
            error = $"Webhook timestamp outside allowed {replayWindowSeconds}s replay window.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool TryGetHeader(IReadOnlyDictionary<string, string> headers, string name, out string value)
    {
        if (headers.TryGetValue(name, out var direct))
        {
            value = direct;
            return true;
        }

        foreach (var kvp in headers)
        {
            if (kvp.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static string? GetFirstHeader(IReadOnlyDictionary<string, string> headers, string first, string second)
    {
        if (TryGetHeader(headers, first, out var v1) && !string.IsNullOrWhiteSpace(v1))
        {
            return v1;
        }

        if (TryGetHeader(headers, second, out var v2) && !string.IsNullOrWhiteSpace(v2))
        {
            return v2;
        }

        return null;
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static HmacVerificationResult Fail(string message) =>
        new(false, null, message);
}
