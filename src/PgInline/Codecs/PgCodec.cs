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
/// An optional binary decoder (<c>decodeBinary</c>, the counterpart of
/// <c>encodeBinary</c>) reads binary-format results when they are requested;
/// a codec without one refuses binary fields explicitly instead of
/// falling back to text decoding. Registering only <c>encodeBinary</c>
/// therefore keeps binary reads refusing with
/// <see cref="NotSupportedException"/> while text paths are unchanged, and
/// registering a <c>decodeBinary</c> counterpart makes synthetic/real binary
/// payloads produced by the encode counterpart decode back through this
/// codec. Exceptions thrown by a supplied binary counterpart propagate to
/// the caller (a malformed payload refuses through the counterpart's own
/// explicit exception, never a silently substituted value). The
/// <c>PgCodecs</c> enum/domain factories register no counterpart: their
/// binary reads decode through the managed catalog mapping bound by the
/// result/reader (see <c>PgResult</c>), or refuse explicitly when that
/// mapping is absent or incomplete.</summary>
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

    // Retained only for PgCodecs.Domain codecs: the base codec whose binary
    // decoder (or catalog decode, for an enum base) reads a domain payload
    // once the catalog mapping confirms the base OID. Internal: no public
    // registry/catalog surface is added.
    internal PgCodec<T>? BinaryBaseCodec { get; init; }

    internal bool HasBinaryDecoder => _decodeBinary is not null;

    public T DecodeBinary(byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_decodeBinary is not null)
            return _decodeBinary(value) ?? throw new InvalidOperationException("A binary codec cannot decode SQL NULL as bytes.");
        var catalog = PgBinaryCatalogAmbient.Current.Value;
        if (catalog is not null && TryDecodeViaCatalog(catalog, value, 0, out T? decoded))
            return decoded ?? throw new InvalidOperationException("A binary codec cannot decode SQL NULL as bytes.");
        throw new NotSupportedException($"PostgreSQL OID {TypeOid} has no binary decoder; binary result fields cannot be read as {typeof(T).Name}.");
    }

    // Catalog decode for codecs registered without a decodeBinary
    // counterpart (PgCodecs enum/domain factories). Enum: label-text payload
    // validated against the catalog -> this codec's text decoder. Domain: catalog base OID must
    // match the retained base codec, whose binary/catalog decode then reads
    // the payload (a deferred enum base without a mapping refuses here, at
    // the nested level). Returns false only when the catalog has no mapping
    // for this OID at all; known-mapping malformed/unknown-value and
    // source-failure cases refuse explicitly from the catalog helpers.
    internal bool TryDecodeViaCatalog(IPgBinaryTypeCatalog catalog, byte[] value, int depth, out T? decoded)
    {
        decoded = default;
        if (depth > 8) return false;
        if (PgBinaryCatalogDecode.TryGetEnumLabel(TypeOid, value, catalog, out string label))
        {
            decoded = Decode(label);
            return true;
        }
        if (PgBinaryCatalogDecode.TryGetDomainBaseOid(TypeOid, catalog, out uint baseOid))
        {
            if (BinaryBaseCodec is not null)
            {
                if (BinaryBaseCodec.TypeOid != baseOid)
                    throw new NotSupportedException(
                        $"PostgreSQL domain OID {TypeOid} maps to base OID {baseOid} in the binary catalog, which does not match the domain codec base OID {BinaryBaseCodec.TypeOid}; the binary domain field cannot be read.");
                if (BinaryBaseCodec.HasBinaryDecoder)
                {
                    decoded = BinaryBaseCodec.DecodeBinary(value);
                    return true;
                }
                if (BinaryBaseCodec.TryDecodeViaCatalog(catalog, value, depth + 1, out decoded))
                    return true;
                throw new NotSupportedException(
                    $"PostgreSQL OID {baseOid}, the base of domain OID {TypeOid}, has no binary decoder in the binary catalog mapping; the binary domain field cannot be read.");
            }
            try
            {
                decoded = PgScalarCodec.DecodeBinary<T>(baseOid, value);
                return true;
            }
            catch (NotSupportedException)
            {
                if (PgBinaryCatalogDecode.TryGetEnumLabel(baseOid, value, catalog, out string baseLabel))
                {
                    decoded = Decode(baseLabel);
                    return true;
                }
                if (PgBinaryCatalogDecode.TryDecodeGeneric<T>(baseOid, value, catalog, depth + 1, out object? generic))
                {
                    decoded = generic is T typed
                        ? typed
                        : throw new InvalidCastException($"PostgreSQL OID {baseOid} cannot be read as {typeof(T).Name}.");
                    return true;
                }
                throw;
            }
        }
        return false;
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

    // PostgreSQL RowDescription can expose a domain's base OID instead of
    // the domain OID (verified live: SELECT 7::domain reports int4/23). A
    // Domain codec (BinaryBaseCodec retained) therefore accepts its declared
    // base OID as well as its own: the payload is the base payload, read
    // through the base codec (binary) or this codec's base text decoder.
    private bool IsDomainBaseOid(uint actualOid) =>
        BinaryBaseCodec is not null && actualOid == BinaryBaseCodec.TypeOid;

    internal PgValue<T> Read(uint actualOid, string? value)
    {
        if (actualOid != TypeOid && !IsDomainBaseOid(actualOid))
            throw new InvalidCastException($"Expected PostgreSQL OID {TypeOid}, received {actualOid}.");
        return value is null ? PgValue<T>.Null : new PgValue<T>(Decode(value));
    }

    internal PgValue<T> ReadBinary(uint actualOid, byte[]? value)
    {
        if (actualOid == TypeOid)
            return value is null ? PgValue<T>.Null : new PgValue<T>(DecodeBinary(value));
        if (IsDomainBaseOid(actualOid))
            return value is null ? PgValue<T>.Null : new PgValue<T>(BinaryBaseCodec!.DecodeBinary(value!));
        throw new InvalidCastException($"Expected PostgreSQL OID {TypeOid}, received {actualOid}.");
    }
}
