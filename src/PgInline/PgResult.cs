using System.Globalization;

namespace PgInline;

/// <summary>Buffered, managed-owned text rows plus PostgreSQL metadata. Unknown
/// types remain available as raw text. Results survive statement/session disposal.</summary>
public sealed record PgResult(IReadOnlyList<string> Columns, IReadOnlyList<string?[]> Rows)
{
    public IReadOnlyList<PgField> Fields { get; init; } = Array.Empty<PgField>();
    public string CommandTag { get; init; } = "";
    /// <summary>DML affected rows; null for commands without a DML count.</summary>
    public long? AffectedRows => ParseAffectedRows(CommandTag);

    internal static long? ParseAffectedRows(string commandTag)
    {
        int first = commandTag.IndexOf(' ');
        if (first < 0) return null;
        string operation = commandTag[..first];
        if (operation is not ("INSERT" or "UPDATE" or "DELETE" or "MERGE" or "COPY")) return null;
        return long.TryParse(commandTag.AsSpan(commandTag.LastIndexOf(' ') + 1),
            NumberStyles.None, CultureInfo.InvariantCulture, out long count) ? count : null;
    }

    public bool IsNull(int row, int ordinal) => Rows[row][ordinal] is null;
    public string? GetText(int row, int ordinal) => Rows[row][ordinal];

    public T Get<T>(int row, int ordinal)
    {
        string value = Rows[row][ordinal] ?? throw new InvalidOperationException("The PostgreSQL field is NULL.");
        return PgScalarCodec.Decode<T>(Fields[ordinal].TypeOid, value);
    }

    public T Get<T>(int row, int ordinal, PgCodec<T> codec) =>
        (codec ?? throw new ArgumentNullException(nameof(codec))).Read(Fields[ordinal].TypeOid, Rows[row][ordinal]).Value;

    public PgValue<T> GetValue<T>(int row, int ordinal, PgCodec<T> codec) =>
        (codec ?? throw new ArgumentNullException(nameof(codec))).Read(Fields[ordinal].TypeOid, Rows[row][ordinal]);

    public T? GetNullable<T>(int row, int ordinal) where T : struct =>
        IsNull(row, ordinal) ? null : Get<T>(row, ordinal);
}
