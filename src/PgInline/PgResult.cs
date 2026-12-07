namespace PgInline;

/// <summary>One simple-query result. Values use PostgreSQL's text representation;
/// SQL NULL is represented as null. Type conversion is not part of this experiment.</summary>
public sealed record PgResult(IReadOnlyList<string> Columns, IReadOnlyList<string?[]> Rows);
