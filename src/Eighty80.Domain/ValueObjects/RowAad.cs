using System.Text;

namespace Eighty80.Domain.ValueObjects;

public readonly record struct RowAad
{
    public string TableName { get; }
    public Guid RowId { get; }
    public string ColumnName { get; }

    public RowAad(string tableName, Guid rowId, string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        if (rowId == Guid.Empty)
        {
            throw new ArgumentException("RowId must not be empty.", nameof(rowId));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);

        TableName = tableName;
        RowId = rowId;
        ColumnName = columnName;
    }

    public string ToAadString() => $"{TableName}:{RowId:D}:{ColumnName}";

    public byte[] ToUtf8Bytes() => Encoding.UTF8.GetBytes(ToAadString());
}
