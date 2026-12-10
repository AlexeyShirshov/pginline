namespace PgInline;

public enum PgTypeKind { Base, Array, Composite, Domain, Enum, Range, Multirange, Pseudo, Other }

/// <summary>Snapshot of PostgreSQL catalog identity. OIDs are database-local;
/// refresh after DDL, rather than relying on a global cache.</summary>
public sealed record PgTypeInfo(uint Oid, string Schema, string Name, PgTypeKind Kind,
    uint ElementOid, uint ArrayOid, uint BaseTypeOid, char Delimiter, uint RelationOid,
    uint RangeSubtypeOid, uint RangeOid, uint MultirangeOid);

public sealed record PgCompositeField(int AttributeNumber, string Name, uint TypeOid,
    int TypeModifier, bool NotNull);
