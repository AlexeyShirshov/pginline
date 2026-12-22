using System.Text;

namespace PgInline;

// Managed catalog mapping for binary enum/domain results (step-4). Binary
// enum payloads carry the label text itself (PostgreSQL enum_send sends the
// label via pq_sendtext, not the pg_enum value OID) and binary domain
// payloads carry only the base-type payload, so decoding needs a pg_catalog
// snapshot: enum type OID -> label set (used to validate the label payload),
// domain OID -> base OID. The mapping is
// internal only (no public registry/catalog API): production populates a
// per-PgInline-lifetime cache with text pg_catalog queries on the buffered
// path (see PgInline.BinaryCatalog.cs); tests supply fakes through results
// and readers. An absent/incomplete mapping never guesses: decode refuses
// explicitly (NotSupportedException), malformed known-enum payloads refuse
// with FormatException.

internal readonly record struct PgEnumLabelValue(string Label);

internal interface IPgBinaryTypeCatalog
{
    bool TryGetEnumLabels(uint typeOid, out IReadOnlyList<PgEnumLabelValue> labels);
    bool TryGetDomainBaseOid(uint typeOid, out uint baseOid);
}

// Per-lifetime snapshot cache (one instance per PgInline engine lifetime;
// never static). First positive mapping per type OID wins for the lifetime,
// so repeated reads within a lifetime are consistent; a new lifetime starts
// with a new cache and re-fetches. OIDs fetched with no enum/domain mapping
// are marked resolved so buffered queries do not refetch them repeatedly.
internal sealed class PgBinaryTypeCatalogCache : IPgBinaryTypeCatalog
{
    private readonly object _gate = new();
    private readonly Dictionary<uint, IReadOnlyList<PgEnumLabelValue>> _enums = new();
    private readonly Dictionary<uint, uint> _domains = new();
    private readonly HashSet<uint> _resolved = new();

    internal void SetEnumLabels(uint typeOid, IReadOnlyList<PgEnumLabelValue> labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        lock (_gate)
        {
            _resolved.Add(typeOid);
            if (labels.Count > 0 && !_enums.ContainsKey(typeOid))
                _enums[typeOid] = Array.AsReadOnly(labels.ToArray());
        }
    }

    internal void SetDomainBaseOid(uint typeOid, uint baseOid)
    {
        lock (_gate)
        {
            _resolved.Add(typeOid);
            if (baseOid != 0 && !_domains.ContainsKey(typeOid))
                _domains[typeOid] = baseOid;
        }
    }

    internal void MarkResolved(uint typeOid)
    {
        lock (_gate) _resolved.Add(typeOid);
    }

    internal bool IsResolved(uint typeOid)
    {
        lock (_gate) return _resolved.Contains(typeOid);
    }

    public bool TryGetEnumLabels(uint typeOid, out IReadOnlyList<PgEnumLabelValue> labels)
    {
        lock (_gate)
        {
            if (_enums.TryGetValue(typeOid, out var found) && found.Count > 0)
            {
                labels = found;
                return true;
            }
        }
        labels = Array.Empty<PgEnumLabelValue>();
        return false;
    }

    public bool TryGetDomainBaseOid(uint typeOid, out uint baseOid)
    {
        lock (_gate)
        {
            if (_domains.TryGetValue(typeOid, out uint found))
            {
                baseOid = found;
                return found != 0;
            }
        }
        baseOid = 0;
        return false;
    }
}

// Execution-context binding for one decode call only: PgResult/PgRowReader/
// PgComposite enter the scope with their own (per-lifetime/fake) catalog
// before invoking a codec/scalar decode, so nested element/field decoders
// (array/range/multirange/composite recursion through PgCodec.DecodeBinary)
// see the same catalog. Nothing is cached here and nothing survives the
// call; outside a scoped decode, PgCodec.DecodeBinary keeps its previous
// no-catalog refusal for codecs without a binary decoder.
internal static class PgBinaryCatalogAmbient
{
    internal static readonly AsyncLocal<IPgBinaryTypeCatalog?> Current = new();

    internal static PgBinaryCatalogScope Enter(IPgBinaryTypeCatalog? catalog) =>
        catalog is null ? default : new(catalog);
}

internal readonly struct PgBinaryCatalogScope : IDisposable
{
    private readonly IPgBinaryTypeCatalog? _previous;
    private readonly bool _active;

    internal PgBinaryCatalogScope(IPgBinaryTypeCatalog catalog)
    {
        _previous = PgBinaryCatalogAmbient.Current.Value;
        PgBinaryCatalogAmbient.Current.Value = catalog;
        _active = true;
    }

    public void Dispose()
    {
        if (_active) PgBinaryCatalogAmbient.Current.Value = _previous;
    }
}

internal static class PgBinaryCatalogDecode
{
    // Known enum mapping + label-text payload -> validated label. PostgreSQL
    // enum_send transmits the label itself (pq_sendtext), so the payload is
    // UTF-8 label text, exactly as in text format. Returns false when the
    // catalog has no (non-empty) enum mapping for the OID (unknown/
    // incomplete: caller refuses without guessing). A known mapping with a
    // non-UTF-8 payload refuses with FormatException; a label outside the
    // mapped set refuses explicitly with NotSupportedException.
    private static readonly Encoding s_strictUtf8 = new UTF8Encoding(false, true);

    internal static bool TryGetEnumLabel(uint typeOid, ReadOnlySpan<byte> payload,
        IPgBinaryTypeCatalog catalog, out string label)
    {
        label = "";
        IReadOnlyList<PgEnumLabelValue> labels;
        bool found;
        try
        {
            found = catalog.TryGetEnumLabels(typeOid, out labels);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new NotSupportedException(
                $"The binary catalog source failed for PostgreSQL OID {typeOid}; the binary enum field cannot be read.", ex);
        }
        if (!found || labels.Count == 0) return false;
        string text;
        try
        {
            text = s_strictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException ex)
        {
            throw new FormatException($"Invalid PostgreSQL binary enum field for OID {typeOid}: not valid UTF-8.", ex);
        }
        foreach (var entry in labels)
        {
            if (string.Equals(entry.Label, text, StringComparison.Ordinal))
            {
                label = entry.Label;
                return true;
            }
        }
        throw new NotSupportedException(
            $"Label '{text}' is not a known label of enum OID {typeOid} in the binary catalog mapping; the binary enum field cannot be read.");
    }

    internal static bool TryGetDomainBaseOid(uint typeOid, IPgBinaryTypeCatalog catalog, out uint baseOid)
    {
        bool found;
        try
        {
            found = catalog.TryGetDomainBaseOid(typeOid, out baseOid);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new NotSupportedException(
                $"The binary catalog source failed for PostgreSQL OID {typeOid}; the binary domain field cannot be read.", ex);
        }
        return found && baseOid != 0;
    }

    // Generic (no-codec) catalog decode used by PgScalarCodec.DecodeBinary:
    // enum -> label object (the caller's is-T check then refuses non-string
    // reads), domain -> base payload decoded generically (recursing for a
    // domain/enum base). Unknown/incomplete mappings return false so the
    // scalar dispatcher keeps its previous NotSupported refusal.
    internal static bool TryDecodeGeneric<T>(uint oid, ReadOnlySpan<byte> payload,
        IPgBinaryTypeCatalog catalog, int depth, out object? decoded)
    {
        decoded = null;
        if (depth > 8) return false;
        if (TryGetEnumLabel(oid, payload, catalog, out string label))
        {
            decoded = label;
            return true;
        }
        if (TryGetDomainBaseOid(oid, catalog, out uint baseOid))
        {
            if (baseOid == oid) return false;
            if (TryDecodeGeneric<T>(baseOid, payload, catalog, depth + 1, out decoded)) return true;
            decoded = PgScalarCodec.DecodeBinary<T>(baseOid, payload);
            return true;
        }
        return false;
    }
}
