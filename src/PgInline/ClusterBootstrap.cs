using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PgInline.Interop;

namespace PgInline;

/// <summary>Initialize a new standalone cluster from the matching pristine build-time seed.
/// No executable is launched by this path. Never modify an existing nonempty directory.</summary>
[SupportedOSPlatform("linux")]
internal static partial class ClusterBootstrap
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const long ExpandedLimit = 256L * 1024 * 1024;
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
            Extract(seed, staging);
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

    private static void Extract(string seed, string staging)
    {
        using var archive = ZipFile.OpenRead(seed);
        long total = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            bool directory = entry.FullName.EndsWith('/');
            string relative = directory ? entry.FullName[..^1] : entry.FullName;
            if (!RuntimePackage.IsSafeRelativePath(relative) || !seen.Add(relative))
                throw new InvalidDataException("Invalid or duplicate PostgreSQL seed entry.");
            int kind = (entry.ExternalAttributes >> 16) & 0xF000;
            if (kind != 0 && kind != (directory ? 0x4000 : 0x8000))
                throw new InvalidDataException("The PostgreSQL seed contains a non-regular file.");
            if (entry.Length < 0 || entry.Length > ExpandedLimit - total)
                throw new InvalidDataException("PostgreSQL seed exceeds its size limit.");
            total += entry.Length;

            string destination = Path.Combine(staging, relative);
            if (directory)
            {
                if (entry.Length != 0)
                    throw new InvalidDataException("Nonempty PostgreSQL seed directory entry.");
                Directory.CreateDirectory(destination, DirectoryMode);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!, DirectoryMode);
            using var input = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            // Enforce actual decompressed size as well as advertised metadata.
            byte[] buffer = new byte[81920];
            long remaining = entry.Length;
            while (remaining > 0)
            {
                int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0) throw new InvalidDataException("Truncated PostgreSQL seed file.");
                output.Write(buffer, 0, read);
                remaining -= read;
            }
            if (input.ReadByte() != -1)
                throw new InvalidDataException("PostgreSQL seed entry is larger than advertised.");
            File.SetUnixFileMode(destination, FileMode0600);
            output.Flush(flushToDisk: true);
        }
        if (File.ReadAllText(Path.Combine(staging, "PG_VERSION")).Trim() != RuntimePackage.MajorVersion ||
            !File.Exists(Path.Combine(staging, "global", "pg_control")) ||
            !Directory.Exists(Path.Combine(staging, "pg_wal")))
            throw new InvalidDataException("The PostgreSQL seed lacks a matching control file or WAL.");
    }

    private static void SyncDirectory(string path)
    {
        int fd = OpenDirectory(path, 0x10000 | 0x80000 /* O_DIRECTORY | O_CLOEXEC */);
        if (fd < 0) throw IoError("Cannot open PostgreSQL directory for fsync");
        try
        {
            if (Fsync(fd) != 0) throw IoError("Cannot synchronize PostgreSQL directory");
        }
        finally
        {
            _ = CloseFd(fd);
        }
    }

    private static IOException IoError(string message) =>
        new($"{message} (Linux errno {Marshal.GetLastPInvokeError()}).");

    [LibraryImport("libc", EntryPoint = "mkdir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Mkdir(string path, uint mode);
    [LibraryImport("libc", EntryPoint = "rmdir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Rmdir(string path);
    [LibraryImport("libc", EntryPoint = "renameat2", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameNoReplace(int oldDir, string oldPath, int newDir, string newPath, uint flags);
    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenDirectory(string path, int flags);
    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int fd);
    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int CloseFd(int fd);
}
