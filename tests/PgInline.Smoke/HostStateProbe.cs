using System.Runtime.InteropServices;

namespace PgInline.Smoke;

/// <summary>Linux x64/ARM64 host-state and actual descriptor-inventory probes.</summary>
internal sealed partial class HostStateProbe
{
    private static readonly string[] Variables =
    [
        "PGDATA", "PGUSER", "PGDATABASE", "TZ", "PGTZ", "PGCLIENTENCODING", "LANG",
        "LC_ALL", "LC_CTYPE", "LC_COLLATE", "LC_MESSAGES", "LC_MONETARY", "LC_NUMERIC", "LC_TIME"
    ];

    private const string Sentinel = "pginline-relative-host-probe.txt";
    private readonly string _absoluteSentinel;
    private readonly Dictionary<string, SortedDictionary<string, string>> _snapshots = new();
    private readonly Dictionary<string, SortedDictionary<string, string>> _fds = new();

    public HostStateProbe()
    {
        _absoluteSentinel = Path.GetFullPath(Sentinel);
        // Do not overwrite any file in a developer's working directory.
        using var stream = new FileStream(_absoluteSentinel, FileMode.CreateNew);
        stream.WriteByte(42);
    }

    public void CheckRelativeFile()
    {
        if (Directory.GetCurrentDirectory() != Path.GetDirectoryName(_absoluteSentinel) ||
            !File.Exists(Sentinel) || File.ReadAllBytes(Sentinel) is not [42])
            throw new InvalidOperationException("Host cwd or relative file I/O was changed.");
    }

    public void Capture(string phase)
    {
        // Finish enumeration before reading links so the probe's own opened
        // directory descriptor is not counted. Ignore vanished/reused entries.
        var descriptors = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var fd in Directory.GetFileSystemEntries("/proc/self/fd"))
        {
            string target = ReadLink(fd);
            if (target.StartsWith('<'))
                continue;
            try
            {
                string number = Path.GetFileName(fd);
                var identity = File.ReadLines("/proc/self/fdinfo/" + number)
                    .Where(line => line.StartsWith("flags:", StringComparison.Ordinal) ||
                                   line.StartsWith("mnt_id:", StringComparison.Ordinal) ||
                                   line.StartsWith("ino:", StringComparison.Ordinal));
                string info = string.Join(";", identity.Select(line => line.Replace('\t', ' ')));
                if (ReadLink(fd) == target)
                    descriptors[number] = target + " | " + info;
            }
            catch (IOException) { /* transient runtime-owned descriptor */ }
        }
        _fds.Add(phase, descriptors);
        foreach (var (fd, identity) in descriptors)
            Console.WriteLine($"FD {phase} {fd}={identity}");
        var state = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["cwd"] = Directory.GetCurrentDirectory(),
            ["locale"] = Marshal.PtrToStringUTF8(GetLocale(6, IntPtr.Zero)) ?? "<unavailable>",
            ["relative-file-visible"] = File.Exists(Sentinel).ToString(),
            ["absolute-file-visible"] = File.Exists(_absoluteSentinel).ToString(),
            ["fd-count"] = descriptors.Count.ToString()
        };
        foreach (var name in Variables)
            state[$"env.{name}"] = Marshal.PtrToStringUTF8(GetEnv(name)) ?? "<unset>";
        for (int fd = 0; fd < 3; fd++)
            state[$"fd.{fd}"] = ReadLink($"/proc/self/fd/{fd}");
        foreach (var line in File.ReadLines("/proc/self/status"))
        {
            if (line.StartsWith("SigBlk:", StringComparison.Ordinal) ||
                line.StartsWith("SigIgn:", StringComparison.Ordinal) ||
                line.StartsWith("SigCgt:", StringComparison.Ordinal))
            {
                var parts = line.Split(':', 2);
                state[parts[0]] = parts[1].Trim();
            }
        }
        for (int which = 0; which < 3; which++)
        {
            if (GetIntervalTimer(which, out var timer) != 0)
                state[$"timer.{which}"] = $"unavailable ({Marshal.GetLastPInvokeError()})";
            else
                state[$"timer.{which}"] =
                    $"interval={timer.IntervalSeconds}:{timer.IntervalMicroseconds};" +
                    $"value={timer.ValueSeconds}:{timer.ValueMicroseconds}";
        }
        _snapshots.Add(phase, state);
        foreach (var pair in state)
            Console.WriteLine($"AUDIT {phase} {pair.Key}={pair.Value}");
    }

    public void Report()
    {
        var baseline = _snapshots["before"];
        foreach (var (phase, state) in _snapshots)
        {
            if (phase is "before" or "warmup")
                continue;
            foreach (var pair in baseline)
                if (state.TryGetValue(pair.Key, out var current) && current != pair.Value)
                {
                    Console.WriteLine($"AUDIT-CHANGED {phase} {pair.Key}: {pair.Value} -> {current}");
                    if (pair.Key is "cwd" or "locale" or "relative-file-visible" or "fd.0" or "fd.1" or "fd.2" or "SigIgn" or "SigCgt" ||
                        pair.Key.StartsWith("env.", StringComparison.Ordinal))
                        throw new InvalidOperationException($"Host isolation invariant changed: {phase} {pair.Key}");
                }
        }
        foreach (var (fd, identity) in _fds["closed"])
            if (!_fds["before"].TryGetValue(fd, out var before) || before != identity)
                Console.WriteLine($"FD-RETAINED closed {fd}={identity}");
        CheckRelativeFile();
        if (Console.ReadLine() != "PgInline host stdin sentinel")
            throw new InvalidOperationException("Host stdin was consumed or redirected.");
        if (!File.Exists(_absoluteSentinel) || File.ReadAllBytes(_absoluteSentinel) is not [42])
            throw new InvalidOperationException("Absolute host file I/O was corrupted.");
        File.Delete(_absoluteSentinel);
        Console.WriteLine("PASS: host-state-probes");
        Console.WriteLine("PASS: host-isolation");
    }

    private static string ReadLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget ?? "<closed or unavailable>";
        }
        catch (IOException)
        {
            return "<closed or unavailable>";
        }
        catch (UnauthorizedAccessException)
        {
            return "<inaccessible>";
        }
    }

    // Environment.GetEnvironmentVariable may observe the managed view rather
    // than libc setenv changes. Inspect the actual process C environment.
    [LibraryImport("libc", EntryPoint = "setlocale")]
    private static partial nint GetLocale(int category, nint locale);

    [LibraryImport("libc", EntryPoint = "getenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetEnv(string name);

    // Linux LP64 struct itimerval consists of two timeval values, each with
    // 64-bit time_t and suseconds_t. This is diagnostic, not a public ABI.
    [StructLayout(LayoutKind.Sequential)]
    private struct IntervalTimer
    {
        public long IntervalSeconds;
        public long IntervalMicroseconds;
        public long ValueSeconds;
        public long ValueMicroseconds;
    }

    [LibraryImport("libc", EntryPoint = "getitimer", SetLastError = true)]
    private static partial int GetIntervalTimer(int which, out IntervalTimer value);
}
