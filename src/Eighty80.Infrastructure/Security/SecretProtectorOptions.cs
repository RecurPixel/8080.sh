using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;

namespace Eighty80.Infrastructure.Security;

public sealed class SecretProtectorOptions
{
    public const string MasterKeyEnvVar = "EIGHTY80_MASTER_KEY";
    public const string MasterKeyVersionEnvVar = "EIGHTY80_MASTER_KEY_VERSION";
    public const string MasterKeyRingEnvVar = "EIGHTY80_MASTER_KEY_RING";
    public const int RequiredKeyBytes = 32;

    public byte ActiveKeyVersion { get; }
    public IReadOnlyDictionary<byte, byte[]> Keys { get; }
    public bool IsEphemeralDevelopmentKey { get; }

    public SecretProtectorOptions(
        byte activeKeyVersion,
        IReadOnlyDictionary<byte, byte[]> keys,
        bool isEphemeralDevelopmentKey = false)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            throw new ArgumentException("At least one encryption key must be provided.", nameof(keys));
        }

        if (!keys.ContainsKey(activeKeyVersion))
        {
            throw new ArgumentException(
                $"ActiveKeyVersion {activeKeyVersion} is not present in the configured key ring.",
                nameof(activeKeyVersion));
        }

        var validated = new Dictionary<byte, byte[]>(keys.Count);
        foreach (var (version, keyBytes) in keys)
        {
            if (keyBytes is null || keyBytes.Length != RequiredKeyBytes)
            {
                throw new ArgumentException(
                    $"Key version {version} must be exactly {RequiredKeyBytes} bytes (256-bit).",
                    nameof(keys));
            }

            validated[version] = keyBytes.ToArray();
        }

        ActiveKeyVersion = activeKeyVersion;
        Keys = validated;
        IsEphemeralDevelopmentKey = isEphemeralDevelopmentKey;
    }

    public static SecretProtectorOptions FromConfiguration(IConfiguration configuration, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var activeVersion = ParseActiveVersion(configuration[MasterKeyVersionEnvVar]);
        var ringRaw = configuration[MasterKeyRingEnvVar];
        var primaryRaw = configuration[MasterKeyEnvVar];

        var keys = new Dictionary<byte, byte[]>();

        if (!string.IsNullOrWhiteSpace(ringRaw))
        {
            foreach (var entry in ringRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var sep = entry.IndexOf(':');
                if (sep <= 0 || sep == entry.Length - 1)
                {
                    throw new InvalidOperationException(
                        $"Invalid {MasterKeyRingEnvVar} entry. Expected '<version>:<base64>'.");
                }

                if (!byte.TryParse(entry.AsSpan(0, sep), out var version))
                {
                    throw new InvalidOperationException(
                        $"Invalid key version in {MasterKeyRingEnvVar}. Expected byte (0-255).");
                }

                keys[version] = DecodeMasterKey(entry[(sep + 1)..], $"{MasterKeyRingEnvVar}[{version}]");
            }
        }

        if (!string.IsNullOrWhiteSpace(primaryRaw))
        {
            keys[activeVersion] = DecodeMasterKey(primaryRaw, MasterKeyEnvVar);
        }

        if (keys.Count == 0)
        {
            if (!isDevelopment)
            {
                throw new InvalidOperationException(
                    $"{MasterKeyEnvVar} is required in non-Development environments.");
            }

            var ephemeralKey = new byte[RequiredKeyBytes];
            RandomNumberGenerator.Fill(ephemeralKey);
            keys[activeVersion] = ephemeralKey;
            return new SecretProtectorOptions(activeVersion, keys, isEphemeralDevelopmentKey: true);
        }

        if (!keys.ContainsKey(activeVersion))
        {
            throw new InvalidOperationException(
                $"{MasterKeyVersionEnvVar}={activeVersion} is not present in the configured key ring.");
        }

        return new SecretProtectorOptions(activeVersion, keys);
    }

    private static byte ParseActiveVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 1;
        }

        if (!byte.TryParse(raw, out var version))
        {
            throw new InvalidOperationException(
                $"Invalid {MasterKeyVersionEnvVar} value '{raw}'. Expected byte (0-255).");
        }

        return version;
    }

    private static byte[] DecodeMasterKey(string base64, string settingName)
    {
        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(base64.Trim());
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"{settingName} must be valid base64.", ex);
        }

        if (decoded.Length != RequiredKeyBytes)
        {
            throw new InvalidOperationException(
                $"{settingName} must decode to exactly {RequiredKeyBytes} bytes (got {decoded.Length}).");
        }

        return decoded;
    }
}
