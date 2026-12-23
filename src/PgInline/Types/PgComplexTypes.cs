namespace PgInline;

public readonly record struct PgArrayDimension(int Length, int LowerBound = 1)
{
    public int UpperBound => checked(LowerBound + (Length - 1));
}

/// <summary>Rectangular PostgreSQL array in row-major order. SQL NULL elements
/// are distinct from empty strings/arrays. Empty arrays have zero dimensions.</summary>
public sealed class PgArray<T>
{
    public IReadOnlyList<PgArrayDimension> Dimensions { get; }
    public IReadOnlyList<PgValue<T>> Values { get; }
    public int Rank => Dimensions.Count;
    public int Count => Values.Count;

    public PgArray(IEnumerable<PgArrayDimension> dimensions, IEnumerable<PgValue<T>> values)
    {
        ArgumentNullException.ThrowIfNull(dimensions);
        ArgumentNullException.ThrowIfNull(values);
        var shape = dimensions.ToArray();
        if (shape.Length > 6) throw new ArgumentException("PostgreSQL supports at most six array dimensions.", nameof(dimensions));
        long count = shape.Length == 0 ? 0 : 1;
        foreach (var dimension in shape)
        {
            if (dimension.Length <= 0) throw new ArgumentException("Nonempty array dimensions must have positive lengths.", nameof(dimensions));
            _ = dimension.UpperBound;
            count *= dimension.Length;
            if (count > int.MaxValue) throw new ArgumentException("Array has too many elements.", nameof(dimensions));
        }
        var flat = values.ToArray();
        if (count != flat.Length) throw new ArgumentException("Element count does not match the array dimensions.", nameof(values));
        Dimensions = Array.AsReadOnly(shape);
        Values = Array.AsReadOnly(flat);
    }

    public static PgArray<T> Vector(params PgValue<T>[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new(values.Length == 0 ? [] : new PgArrayDimension[] { new(values.Length) }, values);
    }

    public static PgArray<T> FromValues(IEnumerable<T> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return Vector(values.Select(static value => new PgValue<T>(value)).ToArray());
    }

    public PgValue<T> GetValue(params int[] indices)
    {
        ArgumentNullException.ThrowIfNull(indices);
        if (Rank == 0 || indices.Length != Rank) throw new ArgumentException("Incorrect array rank.", nameof(indices));
        int flat = 0;
        for (int i = 0; i < Rank; i++)
        {
            var dimension = Dimensions[i];
            long index = (long)indices[i] - dimension.LowerBound;
            if (index < 0 || index >= dimension.Length) throw new IndexOutOfRangeException();
            flat = checked(flat * dimension.Length + (int)index);
        }
        return Values[flat];
    }
}

/// <summary>Native range bounds. Missing bounds are unbounded, not finite
/// infinity values. An empty range is distinct from an unbounded range.</summary>
public readonly record struct PgRange<T>
{
    public bool IsEmpty { get; }
    public PgValue<T> Lower { get; }
    public PgValue<T> Upper { get; }
    public bool LowerInclusive { get; }
    public bool UpperInclusive { get; }

    private PgRange(bool empty)
    {
        this = default;
        IsEmpty = empty;
    }

    public PgRange(PgValue<T> lower, bool lowerInclusive, PgValue<T> upper, bool upperInclusive)
    {
        Lower = lower;
        Upper = upper;
        LowerInclusive = lower.HasValue && lowerInclusive;
        UpperInclusive = upper.HasValue && upperInclusive;
        IsEmpty = false;
    }

    public static PgRange<T> Empty => new(true);
    public static PgRange<T> Unbounded => default;
}

public sealed class PgMultirange<T>
{
    public IReadOnlyList<PgRange<T>> Ranges { get; }
    public PgMultirange(params PgRange<T>[] ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        Ranges = Array.AsReadOnly((PgRange<T>[])ranges.Clone());
    }
}

/// <summary>Named composite or explicitly described anonymous record.
/// Values are owned field text; use the corresponding typed codecs to read them.
/// A composite decoded from a binary-format field additionally retains the raw
/// field bytes: typed reads then decode through the field codec's binary
/// decoder, <see cref="IsNull(int)"/> reflects byte nullness, and
/// <see cref="GetText(int)"/> returns the converted text or refuses when the
/// field has no text representation.</summary>
public sealed class PgComposite
{
    private readonly byte[]?[]? _binaryValues;
    private readonly IPgBinaryTypeCatalog? _binaryCatalog;

    public IReadOnlyList<PgCompositeField> Fields { get; }
    public IReadOnlyList<string?> Values { get; }

    public PgComposite(IReadOnlyList<PgCompositeField> fields, params string?[] values)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(values);
        var shape = fields.ToArray();
        foreach (var field in shape) ArgumentNullException.ThrowIfNull(field);
        if (shape.Length != values.Length) throw new ArgumentException("Record field count mismatch.", nameof(values));
        Fields = Array.AsReadOnly(shape);
        Values = Array.AsReadOnly((string?[])values.Clone());
    }

    // Binary-backed composite: field bytes aligned with Fields; Values carries
    // best-effort converted text (null both for SQL NULL fields and for fields
    // without a generic text conversion — IsNull/GetText disambiguate via the
    // bytes). Internal: only the complex binary decoder constructs these.
    internal PgComposite(IReadOnlyList<PgCompositeField> fields, string?[] values, byte[]?[] binaryValues)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(binaryValues);
        var shape = fields.ToArray();
        foreach (var field in shape) ArgumentNullException.ThrowIfNull(field);
        if (shape.Length != values.Length || shape.Length != binaryValues.Length)
            throw new ArgumentException("Record field count mismatch.", nameof(values));
        Fields = Array.AsReadOnly(shape);
        Values = Array.AsReadOnly((string?[])values.Clone());
        _binaryValues = (byte[]?[])binaryValues.Clone();
        // Capture the catalog bound for the decode that produced these
        // bytes (result/reader scope), so later typed field reads decode
        // enum/domain fields through the same mapping. A composite decoded
        // outside any catalog scope keeps the previous refusal.
        _binaryCatalog = PgBinaryCatalogAmbient.Current.Value;
    }

    internal bool HasBinaryValues => _binaryValues is not null;

    public int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        for (int i = 0; i < Fields.Count; i++)
            if (string.Equals(name, Fields[i].Name, StringComparison.Ordinal)) return i;
        throw new IndexOutOfRangeException(name);
    }

    public string? GetText(int ordinal)
    {
        if (_binaryValues is not null && _binaryValues[ordinal] is not null)
            return Values[ordinal] ?? throw new InvalidOperationException(
                "The binary composite field has no text representation; read it with GetValue/Get and the field codec.");
        return Values[ordinal];
    }

    public bool IsNull(int ordinal) => _binaryValues is not null
        ? _binaryValues[ordinal] is null
        : Values[ordinal] is null;

    public PgValue<T> GetValue<T>(int ordinal, PgCodec<T> codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        uint fieldOid = Fields[ordinal].TypeOid;
        if (_binaryValues is null)
            return codec.Read(fieldOid, Values[ordinal]);
        using var catalogScope = PgBinaryCatalogAmbient.Enter(_binaryCatalog);
        return codec.ReadBinary(fieldOid, _binaryValues[ordinal]);
    }

    public T Get<T>(int ordinal, PgCodec<T> codec) => GetValue(ordinal, codec).Value;
}
