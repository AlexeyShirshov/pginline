using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PgInline;

/// <summary>Locate the relocatable runtime copied by the NuGet build target.</summary>
internal static partial class RuntimePackage
{
    internal const uint Abi = 8;
    internal const string PostgreSqlVersion = "17.5";
    internal const string MajorVersion = "17";
    internal const string SeedName = "pginline-template.zip";
    internal const string ManifestName = "pginline-manifest.json";
    internal const string MinimumGlibc = "2.39";
    private const string NativeFile = "libpginline.so";
    private static readonly Lazy<string> s_currentRid = new(DetectRid);
    private static readonly Lazy<string> s_nativePath = new(SelectNativeLibrary);

    internal static string CurrentRid => s_currentRid.Value;

    private static string DetectRid()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("PgInline requires Linux with glibc; Windows and macOS are not supported.");
        string rid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "linux-x64",
            Architecture.Arm64 => "linux-arm64",
            _ => throw new PlatformNotSupportedException("PgInline requires a 64-bit x64 or ARM64 Linux process.")
        };
        string? text;
        try { text = Marshal.PtrToStringAnsi(GnuGetLibcVersion()); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new PlatformNotSupportedException("PgInline requires glibc; musl and other libc implementations are not supported.", ex);
        }
        if (!Version.TryParse(text, out var version) || version < new Version(2, 39))
            throw new PlatformNotSupportedException($"PgInline requires glibc {MinimumGlibc} or later (found {text ?? "unknown"}).");
        return rid;
    }

    [LibraryImport("libc", EntryPoint = "gnu_get_libc_version")]
    private static partial nint GnuGetLibcVersion();

    private static string PackagedRuntime => Path.Combine(AppContext.BaseDirectory, "pginline-runtime", CurrentRid);

    // NuGet puts native assets under runtimes/RID/native in portable builds
    // and at the output root in RID-specific builds/publishes. Never resolve
    // a different architecture or a system-installed library by name.
    internal static string ResolveNativeLibrary() => s_nativePath.Value;

    private static string SelectNativeLibrary()
    {
        _ = CurrentRid;
        string? developmentPath = Environment.GetEnvironmentVariable("PGINLINE_NATIVE_PATH");
        if (!string.IsNullOrEmpty(developmentPath))
            return Path.GetFullPath(developmentPath);

        string manifest = Path.Combine(PackagedRuntime, ManifestName);
        if (!File.Exists(manifest))
            throw new InvalidDataException($"Missing PgInline runtime manifest for {CurrentRid}.");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(manifest));
        var root = doc.RootElement;
        VerifyIdentity(root);
        string? expected = root.GetProperty("native_sha256").GetString();
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "runtimes", CurrentRid, "native", NativeFile),
            Path.Combine(AppContext.BaseDirectory, NativeFile)
        ];
        foreach (string candidate in candidates)
        {
            if (!File.Exists(candidate)) continue;
            if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Linked native PgInline library: {candidate}.");
            using var input = File.OpenRead(candidate);
            if (string.Equals(Convert.ToHexString(SHA256.HashData(input)), expected, StringComparison.OrdinalIgnoreCase))
                return candidate;
            throw new InvalidDataException($"Native PgInline checksum mismatch for {CurrentRid}: {candidate}.");
        }
        throw new DllNotFoundException($"The PgInline package has no native library for {CurrentRid} in the application output.");
    }

    private static void VerifyIdentity(JsonElement root)
    {
        if (root.GetProperty("schema").GetInt32() != 1 ||
            root.GetProperty("abi").GetUInt32() != Abi ||
            root.GetProperty("postgresql").GetString() != PostgreSqlVersion ||
            root.GetProperty("rid").GetString() != CurrentRid ||
            root.GetProperty("glibc_min").GetString() != MinimumGlibc)
            throw new InvalidDataException($"PgInline runtime manifest is incompatible with {CurrentRid}/ABI {Abi}.");
    }

    internal static string Resolve(string? runtimeDirectory)
    {
        var developmentOverride = runtimeDirectory ??
            Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH");
        var path = Path.GetFullPath(developmentOverride ?? PackagedRuntime);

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
        VerifyIdentity(root);
        // Compare with the library selected once by the process, including
        // explicit development runtime paths. Do not select again from the environment.
        using (var native = File.OpenRead(ResolveNativeLibrary()))
        {
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(native)),
                root.GetProperty("native_sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Native library and runtime manifest do not match.");
        }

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
