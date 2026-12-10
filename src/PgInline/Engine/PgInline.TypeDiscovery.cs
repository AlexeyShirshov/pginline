namespace PgInline;

public sealed partial class PgInline
{
    private const string TypeInfoSelect = """
        SELECT t.oid, n.nspname::text, t.typname::text,
            CASE WHEN t.typinput = 'pg_catalog.array_in'::pg_catalog.regproc THEN 'a'
                ELSE t.typtype::text END,
            t.typelem, t.typarray, t.typbasetype, COALESCE(e.typdelim,t.typdelim)::text,
            t.typrelid, COALESCE(r.rngsubtype,0::oid),
            COALESCE(r.rngtypid,0::oid), COALESCE(r.rngmultitypid,0::oid)
        FROM pg_catalog.pg_type t
        JOIN pg_catalog.pg_namespace n ON n.oid=t.typnamespace
        LEFT JOIN pg_catalog.pg_type e ON e.oid=t.typelem
        LEFT JOIN pg_catalog.pg_range r ON t.oid=r.rngtypid OR t.oid=r.rngmultitypid
        WHERE t.oid =
        """;

    public PgTypeInfo GetTypeInfo(string typeName) => GetTypeInfoAsync(typeName).GetAwaiter().GetResult();
    public PgTypeInfo GetTypeInfo(uint oid) => GetTypeInfoAsync(oid).GetAwaiter().GetResult();

    public async Task<PgTypeInfo> GetTypeInfoAsync(string typeName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
        var result = await QueryAsync(TypeInfoSelect + " pg_catalog.to_regtype($1)::oid",
            new PgCommandOptions(cancellationToken), PgParameter.Text(typeName)).ConfigureAwait(false);
        return ReadTypeInfo(result, typeName);
    }

    public async Task<PgTypeInfo> GetTypeInfoAsync(uint oid, CancellationToken cancellationToken = default)
    {
        var result = await QueryAsync(TypeInfoSelect + " $1",
            new PgCommandOptions(cancellationToken), PgParameter.Oid(oid)).ConfigureAwait(false);
        return ReadTypeInfo(result, oid.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static PgTypeInfo ReadTypeInfo(PgResult result, string requested)
    {
        if (result.Rows.Count != 1)
            throw new KeyNotFoundException($"PostgreSQL type '{requested}' was not found.");
        PgTypeKind kind = result.Get<string>(0, 3) switch
        {
            "a" => PgTypeKind.Array,
            "b" => PgTypeKind.Base,
            "c" => PgTypeKind.Composite,
            "d" => PgTypeKind.Domain,
            "e" => PgTypeKind.Enum,
            "r" => PgTypeKind.Range,
            "m" => PgTypeKind.Multirange,
            "p" => PgTypeKind.Pseudo,
            _ => PgTypeKind.Other
        };
        return new PgTypeInfo(result.Get<uint>(0, 0), result.Get<string>(0, 1),
            result.Get<string>(0, 2), kind, result.Get<uint>(0, 4), result.Get<uint>(0, 5),
            result.Get<uint>(0, 6), result.Get<string>(0, 7).Single(), result.Get<uint>(0, 8),
            result.Get<uint>(0, 9), result.Get<uint>(0, 10), result.Get<uint>(0, 11));
    }

    public IReadOnlyList<PgCompositeField> GetCompositeFields(PgTypeInfo type) =>
        GetCompositeFieldsAsync(type).GetAwaiter().GetResult();

    public async Task<IReadOnlyList<PgCompositeField>> GetCompositeFieldsAsync(PgTypeInfo type,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Kind != PgTypeKind.Composite)
            throw new ArgumentException("Expected a composite type.", nameof(type));
        var result = await QueryAsync("""
            SELECT a.attnum::int4, a.attname::text, a.atttypid, a.atttypmod, a.attnotnull
            FROM pg_catalog.pg_attribute a
            JOIN pg_catalog.pg_type t ON t.typrelid=a.attrelid
            WHERE t.oid=$1 AND a.attnum>0 AND NOT a.attisdropped ORDER BY a.attnum
            """, new PgCommandOptions(cancellationToken), PgParameter.Oid(type.Oid)).ConfigureAwait(false);
        var fields = new PgCompositeField[result.Rows.Count];
        for (int i = 0; i < fields.Length; i++)
            fields[i] = new(result.Get<int>(i, 0), result.Get<string>(i, 1),
                result.Get<uint>(i, 2), result.Get<int>(i, 3), result.Get<bool>(i, 4));
        return Array.AsReadOnly(fields);
    }

    public IReadOnlyList<string> GetEnumLabels(PgTypeInfo type) =>
        GetEnumLabelsAsync(type).GetAwaiter().GetResult();

    public async Task<IReadOnlyList<string>> GetEnumLabelsAsync(PgTypeInfo type,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Kind != PgTypeKind.Enum)
            throw new ArgumentException("Expected an enum type.", nameof(type));
        var result = await QueryAsync("""
            SELECT enumlabel::text FROM pg_catalog.pg_enum
            WHERE enumtypid=$1 ORDER BY enumsortorder
            """, new PgCommandOptions(cancellationToken), PgParameter.Oid(type.Oid)).ConfigureAwait(false);
        var labels = new string[result.Rows.Count];
        for (int i = 0; i < labels.Length; i++) labels[i] = result.Get<string>(i, 0);
        return Array.AsReadOnly(labels);
    }
}
