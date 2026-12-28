using System.Security.Cryptography;
using System.Text;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Ingest;

namespace Eighty80.UnitTests;

public sealed class PresetHmacVerifierTests
{
    private readonly PresetHmacVerifier _verifier = new();
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Body = """{"id":"evt_123","type":"invoice.payment_failed"}"""u8.ToArray();

    private static string HmacHex(string secret, string signingString)
    {
        var key = Encoding.UTF8.GetBytes(secret);
        var data = Encoding.UTF8.GetBytes(signingString);
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, data));
    }

    private static string HmacBase64(byte[] key, string signingString)
    {
        var data = Encoding.UTF8.GetBytes(signingString);
        return Convert.ToBase64String(HMACSHA256.HashData(key, data));
    }

    [Fact]
    public void Stripe_VerifiesRawWhsecMultiV1AndRejectsBadOrExpired()
    {
        const string secret = "whsec_raw_utf8_not_base64!!";
        var ts = Now.ToUnixTimeSeconds().ToString();
        var bodyStr = Encoding.UTF8.GetString(Body);
        var goodSig = HmacHex(secret, $"{ts}.{bodyStr}");

        var ok = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Stripe, Body, secret,
            new Dictionary<string, string> { ["Stripe-Signature"] = $"t={ts},v1=deadbeef,v1={goodSig}" },
            Now));
        Assert.True(ok.IsValid);

        var bad = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Stripe, Body, secret,
            new Dictionary<string, string> { ["Stripe-Signature"] = $"t={ts},v1={new string('0', 64)}" },
            Now));
        Assert.False(bad.IsValid);

        var oldTs = Now.AddSeconds(-301).ToUnixTimeSeconds().ToString();
        var oldSig = HmacHex(secret, $"{oldTs}.{bodyStr}");
        var expired = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Stripe, Body, secret,
            new Dictionary<string, string> { ["Stripe-Signature"] = $"t={oldTs},v1={oldSig}" },
            Now));
        Assert.False(expired.IsValid);
    }

    [Fact]
    public void GitHub_VerifiesSha256HandlesPingAndExtractsDelivery()
    {
        const string secret = "gh_secret_123";
        var sig = HmacHex(secret, Encoding.UTF8.GetString(Body));

        var ok = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.GitHub, Body, secret,
            new Dictionary<string, string>
            {
                ["X-Hub-Signature-256"] = $"sha256={sig}",
                ["X-GitHub-Delivery"] = "deliv-42",
                ["X-GitHub-Event"] = "push"
            },
            Now));
        Assert.True(ok.IsValid);
        Assert.False(ok.IsPing);
        Assert.Equal("deliv-42", ok.IdempotencyKey);

        var ping = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.GitHub, Body, secret,
            new Dictionary<string, string>
            {
                ["X-Hub-Signature-256"] = $"sha256={sig}",
                ["X-GitHub-Event"] = "ping"
            },
            Now));
        Assert.True(ping.IsValid);
        Assert.True(ping.IsPing);

        var bad = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.GitHub, Body, secret,
            new Dictionary<string, string> { ["X-Hub-Signature-256"] = $"sha256={new string('a', 64)}" },
            Now));
        Assert.False(bad.IsValid);
    }

    [Fact]
    public void Sentry_SignsRawBodyWithoutTimestamp()
    {
        const string secret = "sentry_client_secret";
        var sig = HmacHex(secret, Encoding.UTF8.GetString(Body));

        // Even with an arbitrary old Sentry-Hook-Timestamp, Sentry only signs rawBody
        var ok = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Sentry, Body, secret,
            new Dictionary<string, string>
            {
                ["Sentry-Hook-Signature"] = sig,
                ["Sentry-Hook-Timestamp"] = "2020-01-01T00:00:00Z",
                ["Request-ID"] = "sentry-req-99"
            },
            Now));
        Assert.True(ok.IsValid);
        Assert.Equal("sentry-req-99", ok.IdempotencyKey);

        var bad = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Sentry, Body, secret,
            new Dictionary<string, string> { ["Sentry-Hook-Signature"] = new string('b', 64) },
            Now));
        Assert.False(bad.IsValid);
    }

    [Fact]
    public void Paddle_UsesColonDelimiterSemicolonMultiH1AndConfigurableSkew()
    {
        const string secret = "pdl_ntfset_test_secret";
        var ts = Now.ToUnixTimeSeconds().ToString();
        var bodyStr = Encoding.UTF8.GetString(Body);
        var h1 = HmacHex(secret, $"{ts}:{bodyStr}");

        var ok = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Paddle, Body, secret,
            new Dictionary<string, string> { ["Paddle-Signature"] = $"ts={ts};h1=0000;h1={h1}" },
            Now, ReplayWindowSeconds: 300));
        Assert.True(ok.IsValid);

        // Wrong dot delimiter (must be colon) fails
        var wrongDelim = HmacHex(secret, $"{ts}.{bodyStr}");
        var failDelim = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Paddle, Body, secret,
            new Dictionary<string, string> { ["Paddle-Signature"] = $"ts={ts};h1={wrongDelim}" },
            Now));
        Assert.False(failDelim.IsValid);

        // Configurable tighter replay window
        var skewedTs = Now.AddSeconds(-10).ToUnixTimeSeconds().ToString();
        var skewedSig = HmacHex(secret, $"{skewedTs}:{bodyStr}");
        var failSkew = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Paddle, Body, secret,
            new Dictionary<string, string> { ["Paddle-Signature"] = $"ts={skewedTs};h1={skewedSig}" },
            Now, ReplayWindowSeconds: 5));
        Assert.False(failSkew.IsValid);
    }

    [Fact]
    public void StdWebhooks_Base64DecodesWhsecPrefixAndVerifiesMultiV1()
    {
        var rawKey = RandomNumberGenerator.GetBytes(32);
        var secret = "whsec_" + Convert.ToBase64String(rawKey);
        const string msgId = "msg_2abc123";
        var ts = Now.ToUnixTimeSeconds().ToString();
        var bodyStr = Encoding.UTF8.GetString(Body);
        var goodSig = HmacBase64(rawKey, $"{msgId}.{ts}.{bodyStr}");

        var ok = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.StdWebhooks, Body, secret,
            new Dictionary<string, string>
            {
                ["svix-id"] = msgId,
                ["svix-timestamp"] = ts,
                ["svix-signature"] = $"v1,invalid== v1,{goodSig}"
            },
            Now));
        Assert.True(ok.IsValid);
        Assert.Equal(msgId, ok.IdempotencyKey);

        var expired = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.StdWebhooks, Body, secret,
            new Dictionary<string, string>
            {
                ["webhook-id"] = msgId,
                ["webhook-timestamp"] = Now.AddSeconds(-400).ToUnixTimeSeconds().ToString(),
                ["webhook-signature"] = $"v1,{goodSig}"
            },
            Now));
        Assert.False(expired.IsValid);
    }

    [Fact]
    public void Notify_VerifiesV1HexAndExtractsDeliveryId()
    {
        const string secret = "notify_test_secret";
        var ts = Now.ToUnixTimeSeconds().ToString();
        var bodyStr = Encoding.UTF8.GetString(Body);
        var sig = HmacHex(secret, $"{ts}.{bodyStr}");

        var ok = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Notify, Body, secret,
            new Dictionary<string, string>
            {
                ["X-Notify-Signature"] = $"v1={sig}",
                ["X-Notify-Timestamp"] = ts,
                ["X-Notify-Delivery-Id"] = "01940000-0000-7000-8000-000000000001"
            },
            Now));
        Assert.True(ok.IsValid);
        Assert.Equal("01940000-0000-7000-8000-000000000001", ok.IdempotencyKey);

        var bad = _verifier.Verify(new HmacVerificationRequest(
            SourcePreset.Notify, Body, secret,
            new Dictionary<string, string>
            {
                ["X-Notify-Signature"] = $"v1={new string('c', 64)}",
                ["X-Notify-Timestamp"] = ts
            },
            Now));
        Assert.False(bad.IsValid);
    }
}
