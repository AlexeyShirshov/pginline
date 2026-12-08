using System.Security.Cryptography;
using System.Text.Json;

namespace PgInline;

/// <summary>Locate the relocatable runtime copied by the NuGet build target.</summary>
internal static class RuntimePackage
{
    internal const uint Abi = 7;
    internal const string PostgreSqlVersion = "17.5";
    internal const string MajorVersion = "17";
    internal const string SeedName = "pginline-template.zip";
    internal const string ManifestName = "pginline-manifest.json";

    internal static string Resolve(string? runtimeDirectory)
    {
        var developmentOverride = runtimeDirectory ??
            Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH");
        var path = Path.GetFullPath(developmentOverride ??
            Path.Combine(AppContext.BaseDirectory, "pginline-runtime"));

        if (path.Contains('\0'))
            throw new ArgumentException("Runtime directory contains a NUL character.", nameof(runtimeDirectory));
        if (!File.Exists(Path.Combine(path, "share", "postgresql", "postgres.bki")))
            throw new InvalidOperationException($"PgInline runtime resources are missing at '{path}'.");

        string manifest = Path.Combine(path, ManifestName);
        if (File.Exists(manifest))
            VerifyManifest(path, manifest);
        else if (developmentOverride is null)
            throw new InvalidOperationException("The installed PgInline runtime manifest is missing.");
        // The explicit development override may point to a source build's
        // installed runtime for opening an already initialized cluster.
        return path;
    }

    private static void VerifyManifest(string runtime, string manifestPath)
    {
        using var stream = File.OpenRead(manifestPath);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (root.GetProperty("schema").GetInt32() != 1 ||
            root.GetProperty("abi").GetUInt32() != Abi ||
            root.GetProperty("postgresql").GetString() != PostgreSqlVersion ||
            root.GetProperty("rid").GetString() != "linux-x64")
            throw new InvalidDataException("PgInline runtime manifest is incompatible with this managed provider.");

        var files = root.GetProperty("files");
        foreach (var required in new[] { SeedName, "share/postgresql/postgres.bki", "lib/postgresql/plpgsql.so",
            "lib/postgresql/vector.so", "share/postgresql/extension/vector.control",
            "share/postgresql/extension/vector--0.8.2.sql" })
            if (!files.TryGetProperty(required, out _))
                throw new InvalidDataException($"PgInline runtime manifest lacks {required}.");

        foreach (var entry in files.EnumerateObject())
        {
            string relative = entry.Name;
            if (!IsSafeRelativePath(relative))
                throw new InvalidDataException("Invalid relative path in the PgInline runtime manifest.");
            var file = Path.Combine(runtime, relative);
            if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Missing or linked PgInline runtime file: {relative}.");
            using var input = File.OpenRead(file);
            var expected = entry.Value.GetString();
            if (expected is null ||
                !Convert.ToHexString(SHA256.HashData(input)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"PgInline runtime checksum mismatch: {relative}.");
        }
    }

    internal static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.Contains('\0'))
            return false;
        return path.Split('/').All(part => part.Length != 0 && part != "." && part != "..");
    }
}
