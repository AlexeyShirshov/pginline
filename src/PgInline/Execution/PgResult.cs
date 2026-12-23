using System.Globalization;

namespace PgInline;

/// <summary>Buffered, managed-owned rows plus PostgreSQL metadata. Text fields are
/// available as raw text. Binary-format fields (requested with
/// <see cref="PgCommandOptions.ResultFormat"/> set to <see cref="PgFormat.Binary"/>)
/// carry no text representation: their <see cref="Rows"/> entry is null,
/// <see cref="GetText(int, int)"/> refuses, and their value is read through the typed
/// getters, which decode with the binary codec for the field type. Results survive
/// statement/session disposal.</summary>
public sealed record PgResult(IReadOnlyList<string> Columns, IReadOnlyList<string?[]> Rows)
{
    public IReadOnlyList<PgField> Fields { get; init; } = Array.Empty<PgField>();

    // Raw payloads aligned with Rows, present only when at least one field arrived
    // in binary format. A null entry is SQL NULL for a binary field; text-field
    // slots stay null here and are read from Rows instead.
    internal byte[]?[][]? BinaryRows { get; init; }

    // Managed catalog mapping for binary enum/domain fields, bound by the
    // producing PgInline lifetime (buffered production fetch) or by tests
    // (fake seam). Null preserves the previous explicit refusal for
    // enum/domain/custom-without-counterpart fields. Internal only.
    internal IPgBinaryTypeCatalog? BinaryCatalog { get; set; }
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

    private bool IsBinary(int ordinal) => Fields[ordinal].Format == PgFormat.Binary;

    private byte[]? BinaryValue(int row, int ordinal) =>
        BinaryRows is not null ? BinaryRows[row][ordinal] : Rows[row][ordinal] is null ? null : throw new InvalidOperationException("Binary field without binary payload.");

    public bool IsNull(int row, int ordinal) =>
        IsBinary(ordinal) ? BinaryValue(row, ordinal) is null : Rows[row][ordinal] is null;

    public string? GetText(int row, int ordinal) =>
        IsBinary(ordinal)
            ? throw new InvalidOperationException("The field is in binary result format and has no text representation; read it with a typed getter.")
            : Rows[row][ordinal];

    public T Get<T>(int row, int ordinal)
    {
        if (IsBinary(ordinal))
        {
            byte[] value = BinaryValue(row, ordinal) ?? throw new InvalidOperationException("The PostgreSQL field is NULL.");
            using var catalogScope = PgBinaryCatalogAmbient.Enter(BinaryCatalog);
            return PgScalarCodec.DecodeBinary<T>(Fields[ordinal].TypeOid, value);
        }
        string text = Rows[row][ordinal] ?? throw new InvalidOperationException("The PostgreSQL field is NULL.");
        return PgScalarCodec.Decode<T>(Fields[ordinal].TypeOid, text);
    }

    public T Get<T>(int row, int ordinal, PgCodec<T> codec) =>
        GetValue(row, ordinal, codec).Value;

    public PgValue<T> GetValue<T>(int row, int ordinal, PgCodec<T> codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        if (!IsBinary(ordinal))
            return codec.Read(Fields[ordinal].TypeOid, Rows[row][ordinal]);
        using var catalogScope = PgBinaryCatalogAmbient.Enter(BinaryCatalog);
        return codec.ReadBinary(Fields[ordinal].TypeOid, BinaryValue(row, ordinal));
    }

    public T? GetNullable<T>(int row, int ordinal) where T : struct =>
        IsNull(row, ordinal) ? null : Get<T>(row, ordinal);
}
