using System.Security.Cryptography;
using System.Text;
using Eighty80.Application.Abstractions;
using Eighty80.Domain.ValueObjects;

namespace Eighty80.Infrastructure.Security;

/// <summary>
/// AES-256-GCM secret protector with key-ring version byte and row-bound AAD.
/// Wire format: [1B version][12B nonce][16B tag][ciphertext].
/// AAD: UTF-8 "{tableName}:{rowId:D}:{columnName}".
/// </summary>
public sealed class AesGcmSecretProtector : ISecretProtector, IDisposable
{
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int HeaderSize = 1 + NonceSize + TagSize; // 29 bytes

    private readonly byte _activeKeyVersion;
    private readonly Dictionary<byte, byte[]> _keys;
    private bool _disposed;

    public AesGcmSecretProtector(SecretProtectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _activeKeyVersion = options.ActiveKeyVersion;
        _keys = options.Keys.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray());
    }

    public byte ActiveKeyVersion => _activeKeyVersion;

    public byte[] Protect(ReadOnlySpan<byte> plaintext, string tableName, Guid rowId, string columnName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var aad = new RowAad(tableName, rowId, columnName).ToUtf8Bytes();
        var key = _keys[_activeKeyVersion];

        var output = new byte[HeaderSize + plaintext.Length];
        output[0] = _activeKeyVersion;

        var nonce = output.AsSpan(1, NonceSize);
        var tag = output.AsSpan(1 + NonceSize, TagSize);
        var ciphertext = output.AsSpan(HeaderSize);

        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return output;
    }

    public byte[] Unprotect(ReadOnlySpan<byte> ciphertext, string tableName, Guid rowId, string columnName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var aad = new RowAad(tableName, rowId, columnName).ToUtf8Bytes();

        if (ciphertext.Length < HeaderSize)
        {
            throw new CryptographicException("Protected payload is truncated.");
        }

        var version = ciphertext[0];
        if (!_keys.TryGetValue(version, out var key))
        {
            throw new CryptographicException($"Unknown encryption key version: {version}.");
        }

        var nonce = ciphertext.Slice(1, NonceSize);
        var tag = ciphertext.Slice(1 + NonceSize, TagSize);
        var encrypted = ciphertext[HeaderSize..];

        var plaintext = new byte[encrypted.Length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, encrypted, tag, plaintext, aad);
        return plaintext;
    }

    public byte[] ProtectString(string plaintext, string tableName, Guid rowId, string columnName)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            return Protect(bytes, tableName, rowId, columnName);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public string UnprotectString(ReadOnlySpan<byte> ciphertext, string tableName, Guid rowId, string columnName)
    {
        var bytes = Unprotect(ciphertext, tableName, rowId, columnName);
        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var key in _keys.Values)
        {
            CryptographicOperations.ZeroMemory(key);
        }

        _keys.Clear();
        _disposed = true;
    }
}
