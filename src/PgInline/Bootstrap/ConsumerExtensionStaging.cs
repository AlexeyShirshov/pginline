using System.Text.Json;

namespace PgInline;

/// <summary>Managed staging of a consumer extension set into the resolved runtime layout plus the
/// managed <c>dynamic_library_path</c> line in the cluster configuration. Runs entirely before the
/// native engine starts; every failure here fails closed before <c>NativeMethods.Open</c>.
/// The shipped runtime manifest (schema 1) is never modified: staged consumer files are tracked
/// separately in the data directory so a later Open can replace exactly the files this code wrote.</summary>
internal static class ConsumerExtensionStaging
{
    // The Linux native dlopen wrap, the macOS Darwin loader and the Windows loader read this
    // record by the same name (native/src/host_isolation.c;
    // native/platform/macos/darwin_loader.c; native/platform/windows/win_engine_loader.c).
    internal const string TrackingFileName = ".pginline-consumer-extensions.json";
    private const string ManagedMarker = "pginline-managed-consumer-extensions";
    private const string LibraryDirectory = "lib/postgresql";
    private const string ExtensionDirectory = "share/postgresql/extension";

    internal static void Stage(PgConsumerExtensionSet set, string runtimePath, string dataPath)
    {
        ArgumentNullException.ThrowIfNull(set);
        PgConsumerExtensionValidation.ValidateSet(set);
        // A malformed tracking file fails closed before anything is placed, deleted, or configured.
        var previous = ReadTracking(dataPath);

        if (set.Files.Count == 0)
        {
            RemoveStale(previous, new HashSet<string>(StringComparer.OrdinalIgnoreCase), runtimePath);
            string trackingPath = Path.Combine(dataPath, TrackingFileName);
            if (File.Exists(trackingPath))
                File.Delete(trackingPath);
            RemoveManagedConfig(dataPath, runtimePath);
            return;
        }

        // All sources are hash-verified before any destination is touched, so a mismatch or a
        // missing source activates nothing and leaves a previously staged set untouched.
        PgConsumerExtensionValidation.ValidateSources(set);
        Directory.CreateDirectory(dataPath);

        var destinations = new List<(PgConsumerExtensionFile File, string Relative, string FullPath)>();
        foreach (PgConsumerExtensionFile file in set.Files)
        {
            string relative = PgConsumerExtensionValidation.DestinationRelativePath(file);
            string fullPath = DestinationPath(runtimePath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            destinations.Add((file, relative, fullPath));
        }

        var temps = new List<(string Temp, string Destination)>();
        try
        {
            foreach (var destination in destinations)
            {
                string temp = Path.Combine(
                    Path.GetDirectoryName(destination.FullPath)!,
                    ".pginline-staging-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.Copy(destination.File.SourcePath, temp);
                if (!string.Equals(
                    PgConsumerExtensionValidation.ComputeSha256Hex(temp),
                    destination.File.ExpectedSha256,
                    StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(temp);
                    throw new InvalidDataException(
                        $"Consumer extension temp copy hash mismatch for '{destination.File.FileName}'.");
                }
                SetUnixMode(temp, destination.File.Kind);
                temps.Add((temp, destination.FullPath));
            }
            foreach (var temp in temps)
                File.Move(temp.Temp, temp.Destination, overwrite: true);
        }
        catch
        {
            foreach (var temp in temps)
            {
                try
                {
                    if (File.Exists(temp.Temp))
                        File.Delete(temp.Temp);
                }
                catch
                {
                    // Best-effort temp cleanup; the original failure is the reported one.
                }
            }
            throw;
        }

        foreach (var destination in destinations)
        {
            string actual = PgConsumerExtensionValidation.ComputeSha256Hex(destination.FullPath);
            if (!string.Equals(actual, destination.File.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Consumer extension placed file hash mismatch for '{destination.File.FileName}': " +
                    $"expected {destination.File.ExpectedSha256}, actual {actual}.");
            }
        }

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var destination in destinations)
            keep.Add(destination.Relative);
        RemoveStale(previous, keep, runtimePath);
        WriteTracking(dataPath, destinations);
        ApplyManagedConfig(dataPath, runtimePath);
    }

    private static string DestinationPath(string runtimePath, string relative) =>
        Path.GetFullPath(Path.Combine(runtimePath, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static void SetUnixMode(string path, PgConsumerExtensionFileKind kind)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;
        var mode = kind == PgConsumerExtensionFileKind.Library
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead |
              UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
            : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(path, mode);
    }

    private static bool IsManagedDestination(string relative)
    {
        if (!RuntimePackage.IsSafeRelativePath(relative))
            return false;
        string? prefix = null;
        if (relative.StartsWith(LibraryDirectory + "/", StringComparison.Ordinal))
            prefix = LibraryDirectory + "/";
        else if (relative.StartsWith(ExtensionDirectory + "/", StringComparison.Ordinal))
            prefix = ExtensionDirectory + "/";
        if (prefix is null)
            return false;
        string fileName = relative[prefix.Length..];
        return fileName.Length > 0 && !fileName.Contains('/') &&
            !PgConsumerExtensionValidation.IsBundledFileName(fileName);
    }

    private static void RemoveStale(
        IReadOnlyList<(string Path, string Sha256)> previous,
        IReadOnlySet<string> keep,
        string runtimePath)
    {
        foreach (var entry in previous)
        {
            if (keep.Contains(entry.Path))
                continue;
            if (!IsManagedDestination(entry.Path))
                throw new InvalidDataException(
                    $"Consumer extension tracking names an unmanaged destination: '{entry.Path}'.");
            string fullPath = DestinationPath(runtimePath, entry.Path);
            if (File.Exists(fullPath))
                File.Delete(fullPath);
        }
    }

    private static List<(string Path, string Sha256)> ReadTracking(string dataPath)
    {
        string trackingPath = Path.Combine(dataPath, TrackingFileName);
        if (!File.Exists(trackingPath))
            return [];

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllBytes(trackingPath));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Consumer extension tracking file is malformed JSON.", ex);
        }
        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schema", out JsonElement schema) ||
                schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int version) || version != 1 ||
                !root.TryGetProperty("files", out JsonElement files) ||
                files.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Consumer extension tracking file has an unsupported shape.");
            }
            var result = new List<(string Path, string Sha256)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement entry in files.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("path", out JsonElement pathElement) ||
                    pathElement.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("sha256", out JsonElement shaElement) ||
                    shaElement.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException("Consumer extension tracking entry is malformed.");
                }
                string path = pathElement.GetString()!;
                string sha = PgConsumerExtensionValidation.NormalizeSha256(shaElement.GetString()!);
                if (!IsManagedDestination(path) || !seen.Add(path))
                    throw new InvalidDataException(
                        $"Consumer extension tracking entry is unsafe or duplicated: '{path}'.");
                result.Add((path, sha));
            }
            return result;
        }
    }

    private static void WriteTracking(
        string dataPath,
        IReadOnlyList<(PgConsumerExtensionFile File, string Relative, string FullPath)> destinations)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", 1);
            writer.WriteStartArray("files");
            foreach (var destination in destinations.OrderBy(entry => entry.Relative, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("path", destination.Relative);
                writer.WriteString("sha256", destination.File.ExpectedSha256);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
        string temp = Path.Combine(dataPath, ".pginline-consumer-extensions-" + Guid.NewGuid().ToString("N") + ".tmp");
        string trackingPath = Path.Combine(dataPath, TrackingFileName);
        File.WriteAllBytes(temp, buffer.ToArray());
        File.Move(temp, trackingPath, overwrite: true);
    }

    internal static void ApplyManagedConfig(string dataPath, string runtimePath) =>
        WriteConfig(dataPath, runtimePath, managed: true);

    internal static void RemoveManagedConfig(string dataPath, string runtimePath) =>
        WriteConfig(dataPath, runtimePath, managed: false);

    private static void WriteConfig(string dataPath, string runtimePath, bool managed)
    {
        Directory.CreateDirectory(dataPath);
        string confPath = Path.Combine(dataPath, "postgresql.conf");
        string[] lines = File.Exists(confPath) ? File.ReadAllLines(confPath) : [];

        string pkglib = Path.GetFullPath(Path.Combine(runtimePath, "lib", "postgresql"));
        // Library destinations are exactly the pkglib directory, so the consumer location is
        // pkglib by construction and is not duplicated inside the value when they coincide.
        var managedTokens = new List<string> { "$libdir", pkglib };
        var separator = OperatingSystem.IsWindows() ? ";" : ":";

        var output = new List<string>();
        var userTokens = new List<string>();
        int insertAt = -1;
        bool hadManaged = false;
        foreach (string line in lines)
        {
            if (!IsDirectiveLine(line))
            {
                output.Add(line);
                continue;
            }
            if (insertAt < 0)
                insertAt = output.Count;
            if (line.Contains("# " + ManagedMarker, StringComparison.Ordinal))
                hadManaged = true;
            foreach (string token in ParseTokens(line))
            {
                if (!userTokens.Contains(token, StringComparer.Ordinal))
                    userTokens.Add(token);
            }
        }

        if (!managed && !hadManaged)
            return;

        var finalTokens = new List<string>();
        if (managed)
        {
            foreach (string token in managedTokens)
            {
                if (!finalTokens.Contains(token, StringComparer.Ordinal))
                    finalTokens.Add(token);
            }
        }
        foreach (string token in userTokens)
        {
            if (!managed && managedTokens.Contains(token, StringComparer.Ordinal))
                continue;
            if (!finalTokens.Contains(token, StringComparer.Ordinal))
                finalTokens.Add(token);
        }

        if (managed || finalTokens.Count > 0)
        {
            string value = string.Join(separator, finalTokens).Replace("'", "''");
            string directive = managed
                ? $"dynamic_library_path = '{value}' # {ManagedMarker}"
                : $"dynamic_library_path = '{value}'";
            output.Insert(insertAt >= 0 ? insertAt : output.Count, directive);
        }

        File.WriteAllText(confPath, string.Join("\n", output) + (output.Count > 0 ? "\n" : ""));
    }

    private static bool IsDirectiveLine(string line)
    {
        string trimmed = line.TrimStart();
        if (trimmed.StartsWith('#'))
            return false;
        const string prefix = "dynamic_library_path";
        if (!trimmed.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string rest = trimmed[prefix.Length..];
        return rest.Length == 0 || rest.TrimStart().StartsWith('=');
    }

    private static List<string> ParseTokens(string line)
    {
        int marker = line.IndexOf("# " + ManagedMarker, StringComparison.Ordinal);
        string body = marker >= 0 ? line[..marker] : line;
        int equals = body.IndexOf('=');
        if (equals < 0)
            return [];
        string value = body[(equals + 1)..].Trim();
        string literal;
        if (value.StartsWith('\''))
        {
            var chars = new List<char>();
            for (int i = 1; i < value.Length; i++)
            {
                if (value[i] == '\'')
                {
                    if (i + 1 < value.Length && value[i + 1] == '\'')
                    {
                        chars.Add('\'');
                        i++;
                        continue;
                    }
                    break;
                }
                chars.Add(value[i]);
            }
            literal = new string(chars.ToArray());
        }
        else
        {
            int comment = value.IndexOf('#');
            literal = comment >= 0 ? value[..comment] : value;
        }
        var tokens = new List<string>();
        foreach (string part in literal.Split(':', ';'))
        {
            string token = part.Trim();
            if (token.Length > 0 && !tokens.Contains(token, StringComparer.Ordinal))
                tokens.Add(token);
        }
        return tokens;
    }
}
