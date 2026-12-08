using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PgInline.Interop;

namespace PgInline;

/// <summary>Initialize a new standalone cluster from the matching pristine build-time seed.
/// No executable is launched by this path. Never modify an existing nonempty directory.</summary>
[SupportedOSPlatform("linux")]
internal static partial class ClusterBootstrap
{
    private const UnixFileMode FileMode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const string SeedMarker = ".pginline-seed-copy";

    internal static unsafe void EnsureInitialized(string dataPath, string runtimePath)
    {
        var target = new DirectoryInfo(dataPath);
        if (target.LinkTarget is not null)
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

        var seed = Path.Combine(runtimePath, RuntimePackage.SeedName);
        if (!File.Exists(seed))
            throw new InvalidOperationException("The build-time PostgreSQL template is missing; use the matching packaged runtime.");

        string parent = target.Parent?.FullName ??
            throw new IOException("A filesystem root cannot be initialized as a database.");
        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, ".pginline-init-" + Guid.NewGuid().ToString("N"));
        // Exclusive mkdir, same filesystem as destination, owner-only access.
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
            // Persist the copied files, identity and directory entries before
            // exposing a valid PG_VERSION at the destination.
            foreach (var dir in Directory.EnumerateDirectories(staging, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length))
                SyncDirectory(dir);
            SyncDirectory(staging);

            // rmdir only accepts an empty directory. Never replace existing
            // content, even if another initializer won a race.
            if (wasEmpty && Rmdir(dataPath) != 0)
                throw IoError("The target directory is no longer empty");
            if (RenameNoReplace(-100 /* AT_FDCWD */, staging, -100, dataPath, 1 /* RENAME_NOREPLACE */) != 0)
                throw IoError("Cannot publish initialized PostgreSQL cluster without replacing an existing path");
            moved = true;
            SyncDirectory(parent);
        }
        finally
        {
            // Only our random, private staging tree is eligible for cleanup.
            // If publication already succeeded, leave the initialized DB intact.
            if (!moved && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static void SyncDirectory(string path)
    {
        // O_DIRECTORY is not the same numeric constant on x64 and ARM64.
        // Let the matching native library use the platform headers.
        int error = NativeMethods.SyncDirectory(path);
        if (error != 0)
            throw new IOException($"Cannot synchronize PostgreSQL directory (Linux errno {error}).");
    }

    private static IOException IoError(string message) =>
        new($"{message} (Linux errno {Marshal.GetLastPInvokeError()}).");

    [LibraryImport("libc", EntryPoint = "mkdir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Mkdir(string path, uint mode);
    [LibraryImport("libc", EntryPoint = "rmdir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Rmdir(string path);
    [LibraryImport("libc", EntryPoint = "renameat2", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameNoReplace(int oldDir, string oldPath, int newDir, string newPath, uint flags);
}
