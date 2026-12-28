using System.Security.Cryptography;
using System.Text;
using Eighty80.Infrastructure.Security;
using Microsoft.Extensions.Configuration;

namespace Eighty80.UnitTests;

public sealed class AesGcmSecretProtectorTests
{
    private static byte[] NewKey()
    {
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        return key;
    }

    [Fact]
    public void ProtectAndUnprotect_BytesAndString_RoundTripsWithUniqueNonces()
    {
        var options = new SecretProtectorOptions(1, new Dictionary<byte, byte[]> { [1] = NewKey() });
        using var protector = new AesGcmSecretProtector(options);

        var rowId = Guid.CreateVersion7();
        var raw = "whsec_test_secret_value"u8.ToArray();

        var ct1 = protector.Protect(raw, "endpoints", rowId, "hmac_secret_enc");
        var ct2 = protector.Protect(raw, "endpoints", rowId, "hmac_secret_enc");

        // [1B version][12B nonce][16B tag][ciphertext]
        Assert.Equal(AesGcmSecretProtector.HeaderSize + raw.Length, ct1.Length);
        Assert.Equal(1, ct1[0]);
        Assert.Equal(1, ct2[0]);
        Assert.NotEqual(ct1, ct2); // fresh random nonce each call

        var pt1 = protector.Unprotect(ct1, "endpoints", rowId, "hmac_secret_enc");
        var pt2 = protector.Unprotect(ct2, "endpoints", rowId, "hmac_secret_enc");
        Assert.Equal(raw, pt1);
        Assert.Equal(raw, pt2);

        const string secretJson = """{"webhookUrl":"https://hooks.example.com/secret"}""";
        var ctStr = protector.ProtectString(secretJson, "destinations", rowId, "config_json_enc");
        Assert.Equal(secretJson, protector.UnprotectString(ctStr, "destinations", rowId, "config_json_enc"));
    }

    [Fact]
    public void Unprotect_SupportsKeyVersionRotationAndRejectsUnknownVersion()
    {
        var keyV1 = NewKey();
        var keyV2 = NewKey();
        var rowId = Guid.CreateVersion7();

        byte[] ctV1;
        using (var v1Protector = new AesGcmSecretProtector(
            new SecretProtectorOptions(1, new Dictionary<byte, byte[]> { [1] = keyV1 })))
        {
            ctV1 = v1Protector.ProtectString("secret-v1", "endpoints", rowId, "ai_api_key_enc");
            Assert.Equal(1, ctV1[0]);
        }

        // Rotate active version to 2 while keeping 1 in ring
        using (var rotated = new AesGcmSecretProtector(
            new SecretProtectorOptions(2, new Dictionary<byte, byte[]> { [1] = keyV1, [2] = keyV2 })))
        {
            var ctV2 = rotated.ProtectString("secret-v2", "endpoints", rowId, "ai_api_key_enc");
            Assert.Equal(2, ctV2[0]);

            Assert.Equal("secret-v1", rotated.UnprotectString(ctV1, "endpoints", rowId, "ai_api_key_enc"));
            Assert.Equal("secret-v2", rotated.UnprotectString(ctV2, "endpoints", rowId, "ai_api_key_enc"));
        }

        // Dropping key v1 makes v1 ciphertext undecryptable
        using (var v2Only = new AesGcmSecretProtector(
            new SecretProtectorOptions(2, new Dictionary<byte, byte[]> { [2] = keyV2 })))
        {
            Assert.Throws<CryptographicException>(() =>
                v2Only.UnprotectString(ctV1, "endpoints", rowId, "ai_api_key_enc"));
        }
    }

    [Fact]
    public void Unprotect_RejectsCrossRowCrossTableCrossColumnAndBitFlips()
    {
        var options = new SecretProtectorOptions(1, new Dictionary<byte, byte[]> { [1] = NewKey() });
        using var protector = new AesGcmSecretProtector(options);

        var rowId = Guid.CreateVersion7();
        var otherRowId = Guid.CreateVersion7();
        var ct = protector.Protect(Encoding.UTF8.GetBytes("tenant-secret"), "endpoints", rowId, "hmac_secret_enc");

        // Cross-row (copied to another row/tenant)
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(ct, "endpoints", otherRowId, "hmac_secret_enc"));

        // Cross-table
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(ct, "destinations", rowId, "hmac_secret_enc"));

        // Cross-column
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(ct, "endpoints", rowId, "ai_api_key_enc"));

        // Bit-flipped nonce, tag, and ciphertext
        var flipNonce = ct.ToArray();
        flipNonce[1] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(flipNonce, "endpoints", rowId, "hmac_secret_enc"));

        var flipTag = ct.ToArray();
        flipTag[1 + AesGcmSecretProtector.NonceSize] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(flipTag, "endpoints", rowId, "hmac_secret_enc"));

        var flipCiphertext = ct.ToArray();
        flipCiphertext[^1] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(flipCiphertext, "endpoints", rowId, "hmac_secret_enc"));

        // Truncated payload
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(ct.AsSpan(0, AesGcmSecretProtector.HeaderSize - 1), "endpoints", rowId, "hmac_secret_enc"));
    }

    [Fact]
    public void FromConfiguration_FailsFastInNonDevelopmentWhenMissingOrWrongLength()
    {
        var emptyConfig = new ConfigurationBuilder().Build();
        Assert.Throws<InvalidOperationException>(() =>
            SecretProtectorOptions.FromConfiguration(emptyConfig, isDevelopment: false));

        var devOpts = SecretProtectorOptions.FromConfiguration(emptyConfig, isDevelopment: true);
        Assert.True(devOpts.IsEphemeralDevelopmentKey);

        var badLenConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [SecretProtectorOptions.MasterKeyEnvVar] = Convert.ToBase64String(new byte[16])
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            SecretProtectorOptions.FromConfiguration(badLenConfig, isDevelopment: false));

        var validKey = Convert.ToBase64String(NewKey());
        var validRingKey = Convert.ToBase64String(NewKey());
        var ringConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [SecretProtectorOptions.MasterKeyVersionEnvVar] = "2",
                [SecretProtectorOptions.MasterKeyEnvVar] = validKey,
                [SecretProtectorOptions.MasterKeyRingEnvVar] = $"1:{validRingKey}"
            })
            .Build();
        var loaded = SecretProtectorOptions.FromConfiguration(ringConfig, isDevelopment: false);
        Assert.False(loaded.IsEphemeralDevelopmentKey);
        Assert.Equal(2, loaded.ActiveKeyVersion);
        Assert.Contains((byte)1, loaded.Keys.Keys);
        Assert.Contains((byte)2, loaded.Keys.Keys);
    }
}
