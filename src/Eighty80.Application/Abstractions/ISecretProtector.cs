namespace Eighty80.Application.Abstractions;

public interface ISecretProtector
{
    byte[] Protect(ReadOnlySpan<byte> plaintext, string tableName, Guid rowId, string columnName);

    byte[] Unprotect(ReadOnlySpan<byte> ciphertext, string tableName, Guid rowId, string columnName);

    byte[] ProtectString(string plaintext, string tableName, Guid rowId, string columnName);

    string UnprotectString(ReadOnlySpan<byte> ciphertext, string tableName, Guid rowId, string columnName);
}
