namespace PgInline;

/// <summary>SQL NULL is independent of the value's CLR type. The default is NULL.
/// A non-null value may itself represent JSON null, an empty array, or an empty range.</summary>
public readonly struct PgValue<T>
{
    private readonly T? _value;
    public bool HasValue { get; }
    public static PgValue<T> Null => default;
    public T Value => HasValue ? _value! : throw new InvalidOperationException("The PostgreSQL value is NULL.");

    public PgValue(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _value = value;
        HasValue = true;
    }

    public static implicit operator PgValue<T>(T value) => new(value);
}

/// <summary>Explicit, database-local typed conversion. No reflective registry
/// or automatic invocation on the native worker. Text results use the text
/// encoder/decoder; an optional binary encoder is used for parameter binding.
/// An optional binary decoder reads binary-format results when they are
/// requested; a codec without one refuses binary fields explicitly instead of
/// falling back to text decoding.</summary>
public sealed class PgCodec<T>
{
    private readonly Func<T, string> _encode;
    private readonly Func<string, T> _decode;
    private readonly Func<T, byte[]>? _encodeBinary;
    private readonly Func<byte[], T>? _decodeBinary;
    public uint TypeOid { get; }

    public PgCodec(uint typeOid, Func<T, string> encode, Func<string, T> decode,
        Func<T, byte[]>? encodeBinary = null, Func<byte[], T>? decodeBinary = null)
    {
        if (typeOid == 0) throw new ArgumentException("An explicit PostgreSQL OID is required.", nameof(typeOid));
        ArgumentNullException.ThrowIfNull(encode);
        ArgumentNullException.ThrowIfNull(decode);
        TypeOid = typeOid;
        _encode = encode;
        _decode = decode;
        _encodeBinary = encodeBinary;
        _decodeBinary = decodeBinary;
    }

    public string Encode(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        string text = _encode(value) ?? throw new InvalidOperationException("A codec cannot encode SQL NULL as text.");
        if (text.Contains('\0')) throw new FormatException("PostgreSQL text cannot contain NUL.");
        return text;
    }

    public T Decode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return _decode(text);
    }

    public T DecodeBinary(byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_decodeBinary is null)
            throw new NotSupportedException($"PostgreSQL OID {TypeOid} has no binary decoder; binary result fields cannot be read as {typeof(T).Name}.");
        return _decodeBinary(value) ?? throw new InvalidOperationException("A binary codec cannot decode SQL NULL as bytes.");
    }

    public PgParameter Bind(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return _encodeBinary is null ? PgParameter.FromText(TypeOid, Encode(value)) :
            PgParameter.FromBinary(TypeOid, _encodeBinary(value) ??
                throw new InvalidOperationException("A binary codec cannot encode SQL NULL as bytes."));
    }

    public PgParameter BindNull() => PgParameter.Null(TypeOid);
    public PgParameter BindValue(PgValue<T> value) => value.HasValue ? Bind(value.Value) : BindNull();

    internal PgValue<T> Read(uint actualOid, string? value)
    {
        if (actualOid != TypeOid)
            throw new InvalidCastException($"Expected PostgreSQL OID {TypeOid}, received {actualOid}.");
        return value is null ? PgValue<T>.Null : new PgValue<T>(Decode(value));
    }

    internal PgValue<T> ReadBinary(uint actualOid, byte[]? value)
    {
        if (actualOid != TypeOid)
            throw new InvalidCastException($"Expected PostgreSQL OID {TypeOid}, received {actualOid}.");
        return value is null ? PgValue<T>.Null : new PgValue<T>(DecodeBinary(value));
    }
}
