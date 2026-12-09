using System.IO.Compression;

namespace PgInline;

internal static class ClusterSeedArchive
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const long ExpandedLimit = 256L * 1024 * 1024;

    private static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            Directory.CreateDirectory(path, DirectoryMode);
        else Directory.CreateDirectory(path);
    }

    internal static void Extract(string seed, string staging)
    {
        using var archive = ZipFile.OpenRead(seed);
        long total = 0;
        var seen = new HashSet<string>(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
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
                CreateDirectory(destination);
                continue;
            }

            CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(destination, FileMode0600);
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
            output.Flush(flushToDisk: true);
        }
        if (File.ReadAllText(Path.Combine(staging, "PG_VERSION")).Trim() != RuntimePackage.MajorVersion ||
            !File.Exists(Path.Combine(staging, "global", "pg_control")) ||
            !Directory.Exists(Path.Combine(staging, "pg_wal")))
            throw new InvalidDataException("The PostgreSQL seed lacks a matching control file or WAL.");
    }

}
