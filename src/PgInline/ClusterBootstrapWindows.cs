#if PGINLINE_EXPERIMENTAL_WINDOWS
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using PgInline.Interop;

namespace PgInline;

/// <summary>Experimental Windows local-drive staging. Private inherited DACL,
/// exclusive staging creation, native identity regeneration, and same-volume
/// no-replace publication. No external executable at application runtime.</summary>
[SupportedOSPlatform("windows")]
internal static partial class ClusterBootstrapWindows
{
    private const string SeedMarker = ".pginline-seed-copy";
    private const uint MoveWriteThrough = 8;

    internal static void ValidateLocalPath(string path)
    {
        // PostgreSQL uses MAXPGPATH=1024-byte buffers, not Windows'
        // extended 32767-character path limit. Keep room for internal
        // suffixes, temporary files and the same-volume staging name.
        if (path.Length < 3 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            (path[2] != '\\' && path[2] != '/') || path.Any(c => c < 32))
            throw new PlatformNotSupportedException("Experimental Windows requires an absolute local-drive path.");
        try
        {
            if (new UTF8Encoding(false, true).GetByteCount(path) > 700)
                throw new PathTooLongException("PgInline Windows paths must fit in 700 UTF-8 bytes to leave room for PostgreSQL's internal path suffixes.");
        }
        catch (EncoderFallbackException error)
        {
            throw new ArgumentException("The path contains an invalid Unicode sequence.", nameof(path), error);
        }
        string relative = path[3..].Replace('\\','/').TrimEnd('/');
        if (relative.Length != 0 && !RuntimePackage.IsSafeRelativePath(relative))
            throw new ArgumentException("Invalid or ambiguous Windows path component.", nameof(path));
        var drive = new DriveInfo(path[..3]);
        if (drive.DriveType != DriveType.Fixed)
            throw new PlatformNotSupportedException("Experimental Windows requires a local fixed drive.");
    }

    // Use the explicit wide extended namespace for OS P/Invokes, without
    // exposing this prefix to PostgreSQL's UTF-8 path bookkeeping.
    internal static string ExtendedPath(string path) => @"\\?\" + path.Replace('/', '\\');

    internal static unsafe void EnsureInitialized(string dataPath, string runtimePath)
    {
        ValidateLocalPath(dataPath);
        var target = new DirectoryInfo(dataPath);
        if (target.LinkTarget is not null || (target.Exists && (target.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IOException("The PostgreSQL data directory must not be a reparse point.");
        if (File.Exists(dataPath))
            throw new IOException("The PostgreSQL data path is a file, not a directory.");
        string version = Path.Combine(dataPath, "PG_VERSION");
        if (File.Exists(version))
        {
            if (File.Exists(Path.Combine(dataPath, SeedMarker)) ||
                (File.GetAttributes(version) & FileAttributes.ReparsePoint) != 0 ||
                File.ReadAllText(version).Trim() != RuntimePackage.MajorVersion)
                throw new InvalidDataException("Incomplete or incompatible PostgreSQL cluster.");
            return;
        }
        bool wasEmpty = target.Exists;
        if (wasEmpty && target.EnumerateFileSystemInfos().Any())
            throw new IOException("Refusing to initialize a nonempty directory without PG_VERSION.");
        string seed = Path.Combine(runtimePath, RuntimePackage.SeedName);
        if (!File.Exists(seed))
            throw new InvalidDataException("Missing matching Windows seed archive.");
        string parent = target.Parent?.FullName ?? throw new IOException("Cannot initialize a drive root.");
        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, ".pginline-init-" + Guid.NewGuid().ToString("N"));
        ValidateLocalPath(staging);
        CreatePrivateDirectory(staging);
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
            int status = NativeMethods.PrepareSeed(staging, out var output);
            try { PgInline.CheckStatus(status, output, "Cannot prepare Windows template identity"); }
            finally { NativeMethods.Free(output.Data); }
            File.Delete(marker);
            // Do not replace existing directories. Remove only the originally
            // empty target using RemoveDirectoryW (fails if it is nonempty).
            if (wasEmpty)
            {
                target.Refresh();
                if (!target.Exists || target.LinkTarget is not null ||
                    (target.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !RemoveDirectory(ExtendedPath(dataPath)))
                    throw new IOException("The original empty target changed before publication.");
            }
            if (!MoveFileEx(ExtendedPath(staging), ExtendedPath(dataPath), MoveWriteThrough))
                throw IoError("Cannot publish initialized Windows cluster without replacing a target");
            moved = true;
            // Windows has no general directory fsync equivalent. The file
            // flushes and no-replace/write-through move are not a proof of
            // power-loss durability on every filesystem.
        }
        finally
        {
            if (!moved && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static unsafe void CreatePrivateDirectory(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new IOException("Cannot determine current Windows user SID.");
        // Protected DACL, inherited by children: current account and SYSTEM.
        string sddl = $"D:P(A;OICI;FA;;;{sid})(A;OICI;FA;;;SY)";
        if (!ConvertSecurityDescriptor(sddl, 1, out nint descriptor, out _))
            throw IoError("Cannot create a private Windows security descriptor");
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = (uint)sizeof(SecurityAttributes),
                Descriptor = descriptor,
                InheritHandle = 0
            };
            if (!CreateDirectory(ExtendedPath(path), in attributes))
                throw IoError("Cannot create an exclusive private PostgreSQL staging directory");
        }
        finally { _ = LocalFree(descriptor); }
    }

    private static IOException IoError(string message) =>
        new($"{message} (Win32 error {Marshal.GetLastPInvokeError()}).");

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal uint Length;
        internal nint Descriptor;
        internal int InheritHandle;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
        StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertSecurityDescriptor(string sddl, uint revision, out nint descriptor, out uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW",
        StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectory(string path, in SecurityAttributes attributes);

    [LibraryImport("kernel32.dll", EntryPoint = "RemoveDirectoryW",
        StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveDirectory(string path);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW",
        StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string source, string destination, uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
#endif
