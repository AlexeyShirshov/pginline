namespace PgInline;

/// <summary>PostgreSQL interval retains calendar months, days and elapsed
/// microseconds independently. It is not necessarily a TimeSpan.</summary>
public readonly record struct PgInterval(int Months, int Days, long Microseconds);

/// <summary>Time of day with its stored offset east of UTC.</summary>
public readonly record struct PgTimeTz(TimeOnly Time, TimeSpan Offset);

/// <summary>PostgreSQL tuple identifier: block and item offset.</summary>
public readonly record struct PgTid(uint Block, ushort Offset);
