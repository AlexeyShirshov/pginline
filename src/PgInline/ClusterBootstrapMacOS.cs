using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using PgInline.Interop;

namespace PgInline;

/// <summary>Same-volume, no-replace bootstrap for native Darwin clusters.
/// The template is a build-time initdb result; the application performs no
/// child-process launch. Existing clusters are never reinitialized.</summary>
[SupportedOSPlatform("macos")]
internal static partial class ClusterBootstrapMacOS
{
    private const string SeedMarker = ".pginline-seed-copy";
    private const uint RenameExclusive = 0x00000004;
    private const UnixFileMode DirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode0600 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static void ValidateLocalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || path[0] != '/' || path.Any(c => c < 32))
            throw new PlatformNotSupportedException("macOS PgInline requires an absolute local filesystem path.");
        int bytes;
        try { bytes = new UTF8Encoding(false, true).GetByteCount(path); }
        catch (EncoderFallbackException error)
        {
            throw new ArgumentException("The path contains an invalid Unicode sequence.", nameof(path), error);
        }
        // PostgreSQL MAXPGPATH is 1024 bytes. Keep the same conservative
        // room for internal suffixes as the native bridge's path validator.
        if (bytes > 700)
            throw new PathTooLongException("PgInline macOS paths must fit in 700 UTF-8 bytes.");
    }

    internal static unsafe void EnsureInitialized(string dataPath, string runtimePath)
    {
        ValidateLocalPath(dataPath);
        ValidateLocalPath(runtimePath);

        var target = new DirectoryInfo(dataPath);
        if (target.LinkTarget is not null ||
            (target.Exists && (target.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IOException("The PostgreSQL data directory must not be a symbolic link.");
        if (File.Exists(dataPath))
            throw new IOException("The PostgreSQL data path is a file, not a directory.");

        string versionPath = Path.Combine(dataPath, "PG_VERSION");
        if (File.Exists(versionPath))
        {
            if (File.Exists(Path.Combine(dataPath, SeedMarker)) ||
                (File.GetAttributes(versionPath) & FileAttributes.ReparsePoint) != 0 ||
                File.ReadAllText(versionPath).Trim() != RuntimePackage.MajorVersion)
                throw new InvalidDataException("Incomplete or incompatible PostgreSQL cluster; initialization refused.");
            // Native PostgreSQL validates control/catalog versions and locks.
            return;
        }

        bool wasEmpty = target.Exists;
        if (wasEmpty && target.EnumerateFileSystemInfos().Any())
            throw new IOException("Refusing to initialize a nonempty directory without PG_VERSION.");

        string seed = Path.Combine(runtimePath, RuntimePackage.SeedName);
        if (!File.Exists(seed) || (File.GetAttributes(seed) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The matching macOS PostgreSQL seed archive is missing or linked.");

        string parent = target.Parent?.FullName ??
            throw new IOException("A filesystem root cannot be initialized as a database.");
        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, ".pginline-init-" + Guid.NewGuid().ToString("N"));
        if (Mkdir(staging, 448 /* 0700 */) != 0)
            throw IoError("Cannot create private PostgreSQL staging directory");

        bool moved = false;
        try
        {
            ClusterSeedArchive.Extract(seed, staging);
            string marker = Path.Combine(staging, SeedMarker);
            using (var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.WriteByte(1);
                file.Flush(flushToDisk: true);
            }
            File.SetUnixFileMode(marker, FileMode0600);

            int status = NativeMethods.PrepareSeed(staging, out var output);
            try
            {
                PgInline.CheckStatus(status, output, "Cannot initialize PostgreSQL template identity");
            }
            finally
            {
                NativeMethods.Free(output.Data);
            }
            File.Delete(marker);

            // Flush deepest directory entries before their parents and do
            // not expose PG_VERSION until identity and WAL are durable.
            foreach (string directory in Directory.EnumerateDirectories(
                         staging, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length))
                SyncDirectory(directory);
            SyncDirectory(staging);

            // Rmdir succeeds only if the original target is still empty.
            if (wasEmpty && Rmdir(dataPath) != 0)
                throw IoError("The target directory is no longer empty");

            // Darwin renameatx_np(RENAME_EXCL) is atomic and refuses to
            // replace files, directories or symlinks created by a racer.
            if (RenameNoReplace(-2, staging, -2, dataPath, RenameExclusive) != 0)
                throw IoError("Cannot publish initialized PostgreSQL cluster without replacing an existing path");
            moved = true;
            SyncDirectory(parent);
        }
        finally
        {
            if (!moved && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static void SyncDirectory(string path)
    {
        int error = NativeMethods.SyncDirectory(path);
        if (error != 0)
            throw new IOException($"Cannot synchronize PostgreSQL directory (macOS errno {error}).");
    }

    private static IOException IoError(string message) =>
        new($"{message} (macOS errno {Marshal.GetLastPInvokeError()}).");

    [LibraryImport("libSystem.B.dylib", EntryPoint = "mkdir",
        StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Mkdir(string path, uint mode);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "rmdir",
        StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Rmdir(string path);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "renameatx_np",
        StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameNoReplace(int oldDirectory, string oldPath,
        int newDirectory, string newPath, uint flags);
}
