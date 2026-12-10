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
    internal const string MinimumMacOS = "13.0";
    private static string NativeFile => OperatingSystem.IsWindows() ? "pginline_native.dll" :
        OperatingSystem.IsMacOS() ? "libpginline.dylib" : "libpginline.so";
    private static readonly Lazy<string> s_currentRid = new(DetectRid);
    private static readonly Lazy<string> s_nativePath = new(SelectNativeLibrary);

    internal static string CurrentRid => s_currentRid.Value;

    private static string DetectRid()
    {
        if (OperatingSystem.IsWindows())
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("PgInline Windows requires a native x64 process.");
            bool hasDevelopmentOverride =
                Environment.GetEnvironmentVariable("PGINLINE_NATIVE_PATH") is not null ||
                Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH") is not null ||
                Environment.GetEnvironmentVariable("PGINLINE_EXPERIMENTAL_WINDOWS") is not null;
            if (hasDevelopmentOverride &&
                (Environment.GetEnvironmentVariable("PGINLINE_EXPERIMENTAL_WINDOWS") != "1" ||
                 string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PGINLINE_NATIVE_PATH")) ||
                 string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH"))))
                throw new PlatformNotSupportedException("Windows development overrides require both explicit paths and opt-in.");
            return "win-x64";
        }
        if (OperatingSystem.IsMacOS())
        {
            if (!OperatingSystem.IsMacOSVersionAtLeast(13, 0))
                throw new PlatformNotSupportedException($"PgInline macOS requires {MinimumMacOS} or later.");
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "osx-x64",
                Architecture.Arm64 => "osx-arm64",
                _ => throw new PlatformNotSupportedException("PgInline macOS requires a native x64 or ARM64 process.")
            };
        }
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("PgInline supports Linux with glibc, Windows x64 and macOS x64/ARM64.");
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
        {
            string path = Path.GetFullPath(developmentPath);
            if (OperatingSystem.IsWindows())
            {
                ClusterBootstrapWindows.ValidateLocalPath(path);
                string dir = Path.GetFullPath(Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH")!);
                ClusterBootstrapWindows.ValidateLocalPath(dir);
                using var developmentManifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, ManifestName)));
                VerifyIdentity(developmentManifest.RootElement);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked experimental Windows native library.");
                using var native = File.OpenRead(path);
                if (!Convert.ToHexString(SHA256.HashData(native)).Equals(
                    developmentManifest.RootElement.GetProperty("native_sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Experimental Windows native library hash mismatch.");
            }
            else if (OperatingSystem.IsMacOS())
                ClusterBootstrapMacOS.ValidateLocalPath(path);
            return path;
        }

        if (OperatingSystem.IsWindows()) ClusterBootstrapWindows.ValidateLocalPath(PackagedRuntime);
        else if (OperatingSystem.IsMacOS()) ClusterBootstrapMacOS.ValidateLocalPath(PackagedRuntime);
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
            if (OperatingSystem.IsWindows()) ClusterBootstrapWindows.ValidateLocalPath(candidate);
            else if (OperatingSystem.IsMacOS()) ClusterBootstrapMacOS.ValidateLocalPath(candidate);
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
            (OperatingSystem.IsLinux() && root.GetProperty("glibc_min").GetString() != MinimumGlibc) ||
            (OperatingSystem.IsWindows() && !root.GetProperty("windows_experimental").GetBoolean()) ||
            (OperatingSystem.IsMacOS() && root.GetProperty("macos_min").GetString() != MinimumMacOS))
            throw new InvalidDataException($"PgInline runtime manifest is incompatible with {CurrentRid}/ABI {Abi}.");
    }

    internal static string Resolve(string? runtimeDirectory)
    {
        var developmentOverride = runtimeDirectory ??
            Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH");
        var path = Path.GetFullPath(developmentOverride ?? PackagedRuntime);
        if (OperatingSystem.IsWindows()) ClusterBootstrapWindows.ValidateLocalPath(path);
        else if (OperatingSystem.IsMacOS()) ClusterBootstrapMacOS.ValidateLocalPath(path);

        if (path.Contains('\0'))
            throw new ArgumentException("Runtime directory contains a NUL character.", nameof(runtimeDirectory));
        if (!File.Exists(Path.Combine(path, "share", "postgresql", "postgres.bki")))
            throw new InvalidOperationException($"PgInline runtime resources are missing at '{path}'.");

        string manifest = Path.Combine(path, ManifestName);
        if (File.Exists(manifest))
            VerifyManifest(path, manifest);
        else if (developmentOverride is null || OperatingSystem.IsWindows())
            throw new InvalidOperationException("The matching PgInline runtime manifest is missing.");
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
        string[] requiredFiles = OperatingSystem.IsWindows()
            ? [SeedName, "share/postgresql/postgres.bki", "lib/postgresql/plpgsql",
                "lib/postgresql/vector", "share/postgresql/extension/vector.control",
                "share/postgresql/extension/vector--0.8.2.sql"]
            : OperatingSystem.IsMacOS()
                ? [SeedName, "share/postgresql/postgres.bki", "lib/postgresql/plpgsql.dylib",
                    "lib/postgresql/vector.dylib", "share/postgresql/extension/vector.control",
                    "share/postgresql/extension/vector--0.8.2.sql"]
                : [SeedName, "share/postgresql/postgres.bki", "lib/postgresql/plpgsql.so",
                    "lib/postgresql/vector.so", "share/postgresql/extension/vector.control",
                    "share/postgresql/extension/vector--0.8.2.sql"];
        foreach (var required in requiredFiles)
            if (!files.TryGetProperty(required, out _))
                throw new InvalidDataException($"PgInline runtime manifest lacks {required}.");

        var seen = new HashSet<string>(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in files.EnumerateObject())
        {
            string relative = entry.Name;
            if (!IsSafeRelativePath(relative) || !seen.Add(relative))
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
        return path.Split('/').All(part =>
        {
            if (part.Length == 0 || part is "." or "..") return false;
            if (!OperatingSystem.IsWindows()) return true;
            if (part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            string stem = part.Split('.')[0].ToUpperInvariant();
            return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
                !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                    stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]));
        });
    }
}
