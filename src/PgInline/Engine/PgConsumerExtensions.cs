using System.Security.Cryptography;

namespace PgInline;

/// <summary>Kind of one consumer-supplied extension file staged by
/// <see cref="PgInline.Open(string, string?, PgConsumerExtensionSet)"/>.</summary>
public enum PgConsumerExtensionFileKind
{
    /// <summary>Shared library placed under <c>lib/postgresql</c> of the resolved runtime.</summary>
    Library,

    /// <summary>Extension control file placed under <c>share/postgresql/extension</c>.</summary>
    Control,

    /// <summary>Extension SQL file placed under <c>share/postgresql/extension</c>.</summary>
    Sql,
}

/// <summary>One consumer-supplied extension file: an existing source file, the destination
/// file name inside the resolved runtime layout, its kind, and the expected SHA-256 of its bytes.</summary>
/// <remarks><para>Trust warning: a consumer library (<c>.so</c>/<c>.dylib</c>/<c>.dll</c>) is native
/// code. If the native engine layer accepts and loads it, it runs inside the host process with the
/// host's privileges; PgInline is not a sandbox for it. Only supply files from a trusted source
/// whose SHA-256 you verified out of band.</para>
/// <para>Staging the file and writing the managed cluster configuration do not by themselves prove
/// that the engine will accept the library on every platform; native acceptance is a separate
/// remainder from the managed staging in this API.</para></remarks>
public sealed record PgConsumerExtensionFile
{
    /// <summary>Creates a validated file declaration. The source is not read until Open staging.</summary>
    /// <param name="sourcePath">Existing consumer file to stage; may be absolute or relative to the current directory.</param>
    /// <param name="fileName">Destination file name only (no directories), with a suffix matching <paramref name="kind"/>.</param>
    /// <param name="kind">Library, control, or SQL placement kind.</param>
    /// <param name="expectedSha256">64-hex SHA-256 of the source bytes; surrounding whitespace and letter case are normalized.</param>
    public PgConsumerExtensionFile(string sourcePath, string fileName, PgConsumerExtensionFileKind kind, string expectedSha256)
    {
        Kind = PgConsumerExtensionValidation.RequireKind(kind);
        SourcePath = PgConsumerExtensionValidation.RequireSourcePath(sourcePath);
        FileName = PgConsumerExtensionValidation.RequireFileName(fileName, Kind);
        ExpectedSha256 = PgConsumerExtensionValidation.NormalizeSha256(expectedSha256);
    }

    /// <summary>Consumer source path to stage from.</summary>
    public string SourcePath { get; }

    /// <summary>Destination file name inside the runtime layout (never a path).</summary>
    public string FileName { get; }

    /// <summary>Placement kind of this file.</summary>
    public PgConsumerExtensionFileKind Kind { get; }

    /// <summary>Expected SHA-256 of the source bytes, normalized to lowercase hex.</summary>
    public string ExpectedSha256 { get; }
}

/// <summary>An explicit, hash-pinned set of consumer-supplied extension files for one Open.
/// The accepted set is the only consumer extension configuration for that Open; there is no
/// auto-discovery and no network access.</summary>
/// <remarks><para>Trust warning: consumer libraries are native code in the host process if the
/// engine loads them. Supply only trusted files with out-of-band verified hashes.</para>
/// <para>An empty set behaves like the legacy Open without a set, except that files and the
/// managed <c>dynamic_library_path</c> line staged by a previous consumer Open for the same
/// data/runtime directories are removed.</para></remarks>
public sealed record PgConsumerExtensionSet
{
    /// <summary>Creates a validated snapshot set. Duplicate destinations are rejected.</summary>
    /// <param name="files">Declared consumer files; may be empty.</param>
    public PgConsumerExtensionSet(IEnumerable<PgConsumerExtensionFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var snapshot = files.ToArray();
        foreach (PgConsumerExtensionFile file in snapshot)
        {
            if (file is null)
                throw new ArgumentException("Consumer extension set contains a null file.", nameof(files));
        }
        Files = Array.AsReadOnly(snapshot);
        PgConsumerExtensionValidation.ValidateSet(this);
    }

    /// <summary>The empty set: no consumer files.</summary>
    public static PgConsumerExtensionSet Empty { get; } = new(Array.Empty<PgConsumerExtensionFile>());

    /// <summary>Declared consumer files in declaration order.</summary>
    public IReadOnlyList<PgConsumerExtensionFile> Files { get; }
}

internal static class PgConsumerExtensionValidation
{
    internal static PgConsumerExtensionFileKind RequireKind(PgConsumerExtensionFileKind kind) =>
        Enum.IsDefined(kind)
            ? kind
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown consumer extension file kind.");

    internal static string RequireSourcePath(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        if (sourcePath.Contains('\0'))
            throw new ArgumentException("Consumer extension source path contains a NUL character.", nameof(sourcePath));
        return sourcePath;
    }

    internal static string RequireFileName(string fileName, PgConsumerExtensionFileKind kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains('\0') ||
            fileName is "." or ".." || !fileName.All(IsAllowedFileNameChar) ||
            fileName.Split('.')[0].Length == 0)
        {
            throw new ArgumentException(
                "Consumer extension destination must be a plain file name without directories or traversal.",
                nameof(fileName));
        }
        bool suffixOk = kind switch
        {
            PgConsumerExtensionFileKind.Library =>
                fileName.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase),
            PgConsumerExtensionFileKind.Control =>
                fileName.EndsWith(".control", StringComparison.OrdinalIgnoreCase),
            PgConsumerExtensionFileKind.Sql =>
                fileName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        if (!suffixOk)
            throw new ArgumentException(
                $"Consumer extension file name '{fileName}' does not match its kind '{kind}'.", nameof(fileName));
        if (IsBundledFileName(fileName))
            throw new ArgumentException(
                $"Consumer extension file name '{fileName}' collides with a bundled extension file and is rejected.",
                nameof(fileName));
        return fileName;
    }

    private static bool IsAllowedFileNameChar(char value) =>
        value is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '+' or '-';

    internal static bool IsBundledFileName(string fileName)
    {
        string lower = fileName.ToLowerInvariant();
        return lower is "plpgsql" or "plpgsql.so" or "plpgsql.dylib" or "plpgsql.dll" or "plpgsql.control" ||
            lower is "vector" or "vector.so" or "vector.dylib" or "vector.dll" or "vector.control" ||
            lower.StartsWith("plpgsql--", StringComparison.Ordinal) ||
            lower.StartsWith("vector--", StringComparison.Ordinal);
    }

    internal static string NormalizeSha256(string expectedSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSha256);
        string normalized = expectedSha256.Trim().ToLowerInvariant();
        if (normalized.Length != 64 || !normalized.All(Uri.IsHexDigit))
            throw new ArgumentException(
                "Expected SHA-256 must be exactly 64 hexadecimal characters.", nameof(expectedSha256));
        return normalized;
    }

    internal static string DestinationRelativePath(PgConsumerExtensionFile file) => file.Kind switch
    {
        PgConsumerExtensionFileKind.Library => "lib/postgresql/" + file.FileName,
        PgConsumerExtensionFileKind.Control or PgConsumerExtensionFileKind.Sql =>
            "share/postgresql/extension/" + file.FileName,
        _ => throw new ArgumentOutOfRangeException(nameof(file), file.Kind, "Unknown consumer extension file kind."),
    };

    internal static void ValidateFile(PgConsumerExtensionFile file)
    {
        _ = RequireKind(file.Kind);
        _ = RequireSourcePath(file.SourcePath);
        _ = RequireFileName(file.FileName, file.Kind);
        _ = NormalizeSha256(file.ExpectedSha256);
        if (!RuntimePackage.IsSafeRelativePath(DestinationRelativePath(file)))
            throw new ArgumentException($"Consumer extension destination is not a safe relative path: '{file.FileName}'.");
    }

    internal static void ValidateSet(PgConsumerExtensionSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PgConsumerExtensionFile file in set.Files)
        {
            ValidateFile(file);
            string destination = DestinationRelativePath(file);
            if (!destinations.Add(destination))
                throw new ArgumentException($"Duplicate consumer extension destination '{destination}'.");
        }
    }

    internal static void ValidateSources(PgConsumerExtensionSet set)
    {
        ValidateSet(set);
        foreach (PgConsumerExtensionFile file in set.Files)
        {
            if (Directory.Exists(file.SourcePath) || !File.Exists(file.SourcePath))
                throw new FileNotFoundException(
                    $"Consumer extension source file not found: '{file.SourcePath}'.", file.SourcePath);
            string actual = ComputeSha256Hex(file.SourcePath);
            if (!string.Equals(actual, file.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Consumer extension SHA-256 mismatch for '{file.FileName}' (source '{file.SourcePath}'): " +
                    $"expected {file.ExpectedSha256}, actual {actual}.");
            }
        }
    }

    internal static string ComputeSha256Hex(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
