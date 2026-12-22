namespace PgInline;

// Production binary enum/domain catalog fetch (step-4). The mapping lives
// in a per-PgInline-lifetime cache (never static): a new engine lifetime
// gets a new cache and re-fetches, so stale mappings from a disposed
// lifetime are never reused. Fetch runs only on the buffered path, after
// the caller's result has been materialized by the dispatcher, and only
// through the existing text query path (the catalog queries themselves are
// never issued in binary result format).

// Streaming limitation (honest seam boundary): a PgRowReader exclusively
// owns the shared session until consumed or disposed (EnsureNoReader), so
// a catalog fetch cannot run safely while streaming reads are in flight
// (session/FIFO competition). Production streaming enum/domain reads
// therefore use only mappings already cached in this lifetime by an
// earlier buffered query, and refuse explicitly (NotSupportedException)
// otherwise — no fallback, no guessing, and no claim that a production
// streaming fetch works. Live streaming fetch, if wanted, is step-5 scope
// (authored live test + CI); local acceptance uses the fake seam on
// results/readers directly.
public sealed partial class PgInline
{
    internal IPgBinaryTypeCatalog? BinaryCatalog => _binaryCatalog;

    private const string EnumCatalogSql = """
        SELECT e.oid, e.enumlabel::text
        FROM pg_catalog.pg_enum e
        JOIN pg_catalog.pg_type t ON t.oid = e.enumtypid
        WHERE e.enumtypid = $1 ORDER BY e.enumsortorder
        """;

    private const string DomainCatalogSql = """
        SELECT t.typbasetype
        FROM pg_catalog.pg_type t
        WHERE t.oid = $1 AND t.typtype = 'd'
        """;

    private async Task<PgBatchResult> AttachBinaryCatalogAfterBatchAsync(
        Task<PgBatchResult> enqueued, CancellationToken cancellationToken)
    {
        var batch = await enqueued.ConfigureAwait(false);
        await AttachBinaryCatalogAsync(batch.Results, cancellationToken).ConfigureAwait(false);
        return batch;
    }

    internal async Task AttachBinaryCatalogAsync(PgResult result, CancellationToken cancellationToken)
    {
        result.BinaryCatalog = _binaryCatalog;
        var oids = BinaryFieldOids(result);
        if (oids.Count != 0)
            await EnsureBinaryCatalogAsync(oids, cancellationToken).ConfigureAwait(false);
    }

    internal async Task AttachBinaryCatalogAsync(IReadOnlyList<PgResult> results, CancellationToken cancellationToken)
    {
        var oids = new HashSet<uint>();
        foreach (var result in results)
        {
            result.BinaryCatalog = _binaryCatalog;
            foreach (uint oid in BinaryFieldOids(result)) oids.Add(oid);
        }
        if (oids.Count != 0)
            await EnsureBinaryCatalogAsync(oids, cancellationToken).ConfigureAwait(false);
    }

    private static List<uint> BinaryFieldOids(PgResult result)
    {
        var oids = new List<uint>();
        foreach (var field in result.Fields)
        {
            if (field.Format == PgFormat.Binary && !oids.Contains(field.TypeOid))
                oids.Add(field.TypeOid);
        }
        return oids;
    }

    private async Task EnsureBinaryCatalogAsync(IEnumerable<uint> typeOids, CancellationToken cancellationToken)
    {
        foreach (uint oid in typeOids)
        {
            if (_binaryCatalog.IsResolved(oid)) continue;
            try
            {
                var enumResult = await QueryAsync(EnumCatalogSql,
                    new PgCommandOptions(cancellationToken), PgParameter.Oid(oid)).ConfigureAwait(false);
                if (enumResult.Rows.Count > 0)
                {
                    var labels = new PgEnumLabelValue[enumResult.Rows.Count];
                    for (int i = 0; i < labels.Length; i++)
                        labels[i] = new(enumResult.Get<uint>(i, 0), enumResult.Get<string>(i, 1));
                    _binaryCatalog.SetEnumLabels(oid, labels);
                    continue;
                }
                var domainResult = await QueryAsync(DomainCatalogSql,
                    new PgCommandOptions(cancellationToken), PgParameter.Oid(oid)).ConfigureAwait(false);
                if (domainResult.Rows.Count == 1)
                {
                    uint baseOid = domainResult.Get<uint>(0, 0);
                    if (baseOid != 0) _binaryCatalog.SetDomainBaseOid(oid, baseOid);
                }
                _binaryCatalog.MarkResolved(oid);
            }
            catch (Exception)
            {
                // Incomplete/source-failed catalog: leave the OID unresolved
                // (a later buffered query in this lifetime may retry) and
                // let decoding refuse explicitly. The already-materialized
                // caller result is not failed by a mapping fetch failure.
            }
        }
    }
}
