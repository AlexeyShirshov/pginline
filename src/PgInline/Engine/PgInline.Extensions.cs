namespace PgInline;

/// <summary>Catalog availability and installed version. Reviewed identifies
/// only extensions shipped and tested by this release, not arbitrary modules;
/// consumer-staged extensions are likewise not marked Reviewed.</summary>
public sealed record PgExtensionInfo(string Name, string DefaultVersion, string? InstalledVersion, bool Reviewed);

public sealed partial class PgInline
{
    public IReadOnlyList<PgExtensionInfo> GetExtensions() => GetExtensionsAsync().GetAwaiter().GetResult();

    public async Task<IReadOnlyList<PgExtensionInfo>> GetExtensionsAsync(CancellationToken cancellationToken = default)
    {
        var result = await QueryAsync("""
            SELECT name::text, default_version::text, installed_version::text
            FROM pg_catalog.pg_available_extensions ORDER BY name
            """, cancellationToken).ConfigureAwait(false);
        var items = new PgExtensionInfo[result.Rows.Count];
        for (int i = 0; i < items.Length; i++)
        {
            string name = result.Get<string>(i, 0);
            string version = result.Get<string>(i, 1);
            items[i] = new(name, version, result.GetText(i, 2),
                (name == "plpgsql" && version == "1.0") || (name == "vector" && version == "0.8.2"));
        }
        return Array.AsReadOnly(items);
    }
}
