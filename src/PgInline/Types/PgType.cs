namespace PgInline;

/// <summary>Stable PostgreSQL built-in type OIDs. Extension OIDs are database-specific.</summary>
public enum PgType : uint
{
    Unknown = 0,
    Boolean = 16,
    Bytea = 17,
    Int64 = 20,
    Int16 = 21,
    Int32 = 23,
    Int32Array = 1007,
    Text = 25,
    Json = 114,
    Jsonb = 3802,
    Oid = 26,
    Tid = 27,
    Xid = 28,
    Float32 = 700,
    Float64 = 701,
    Char = 1042,
    Varchar = 1043,
    Date = 1082,
    Time = 1083,
    Timestamp = 1114,
    TimestampTz = 1184,
    Interval = 1186,
    TimeTz = 1266,
    Bit = 1560,
    Varbit = 1562,
    Numeric = 1700,
    Record = 2249,
    Uuid = 2950,
    Xid8 = 5069
}

public enum PgFormat : short { Text = 0, Binary = 1 }

/// <summary>RowDescription metadata, including type identity and wire format.
/// TableOid and AttributeNumber are zero for expressions without an origin.</summary>
public sealed record PgField(string Name, uint TypeOid, uint TableOid, short AttributeNumber,
    short TypeSize, int TypeModifier, PgFormat Format);
