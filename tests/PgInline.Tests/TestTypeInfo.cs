namespace PgInline.Tests;

/// <summary>Synthetic catalog identities for codec factory tests (no engine).</summary>
internal static class TestTypeInfo
{
    public static PgTypeInfo ArrayOf(uint elementOid, char delimiter = ',') =>
        new(1001, "public", "_array", PgTypeKind.Array, elementOid, 1001, 0, delimiter, 0, 0, 0, 0);

    public static PgTypeInfo RangeOf(uint subtypeOid) =>
        new(1002, "public", "range", PgTypeKind.Range, 0, 0, 0, ',', 0, subtypeOid, 1002, 0);

    public static PgTypeInfo MultirangeOf(uint subtypeOid) =>
        new(1003, "public", "multirange", PgTypeKind.Multirange, 0, 0, 0, ',', 0, subtypeOid, 0, 1003);

    public static PgTypeInfo CompositeOf() =>
        new(1004, "public", "composite", PgTypeKind.Composite, 0, 0, 0, ',', 4242, 0, 0, 0);

    public static PgTypeInfo Base(uint oid, string name) =>
        new(oid, "public", name, PgTypeKind.Base, 0, 0, 0, ',', 0, 0, 0, 0);

    public static PgTypeInfo Enum(uint oid = 9001) =>
        new(oid, "public", "mood", PgTypeKind.Enum, 0, 0, 0, ',', 0, 0, 0, 0);

    public static PgTypeInfo Domain(uint oid, uint baseOid) =>
        new(oid, "public", "domain", PgTypeKind.Domain, 0, 0, baseOid, ',', 0, 0, 0, 0);
}
