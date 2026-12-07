using System.Collections.ObjectModel;
using System.Globalization;

namespace PgInline;

/// <summary>A PostgreSQL SQL error received on a session that reached ReadyForQuery.</summary>
public sealed class PgSqlException : Exception
{
    internal PgSqlException(Dictionary<char, string> fields)
        : base(fields.GetValueOrDefault('M') ?? "PostgreSQL query failed")
    {
        Fields = new ReadOnlyDictionary<char, string>(fields);
    }

    /// <summary>Original PostgreSQL ErrorResponse fields, copied into managed memory.</summary>
    public IReadOnlyDictionary<char, string> Fields { get; }
    public string? SqlState => Get('C');
    public string? Severity => Get('V') ?? Get('S');
    public string? Detail => Get('D');
    public string? Hint => Get('H');
    public string? SchemaName => Get('s');
    public string? TableName => Get('t');
    public string? ColumnName => Get('c');
    public string? DataTypeName => Get('d');
    public string? ConstraintName => Get('n');
    public int? Position => int.TryParse(Get('P'), NumberStyles.None, CultureInfo.InvariantCulture, out int position)
        ? position : null;

    private string? Get(char field) => Fields.TryGetValue(field, out var value) ? value : null;
}
