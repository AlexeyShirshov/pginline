using System.Runtime.InteropServices;

namespace PgInline.Smoke;

/// <summary>Linux x64 diagnostic probes. Known PoC side effects are recorded,
/// not treated as passing isolation guarantees. See docs/host-state-audit.md.</summary>
internal sealed partial class HostStateProbe
{
    private static readonly string[] Variables =
    [
        "PGDATA", "PGUSER", "PGDATABASE", "TZ", "PGTZ", "PGCLIENTENCODING", "LANG"
    ];

    private const string Sentinel = "pginline-relative-host-probe.txt";
    private readonly string _absoluteSentinel;
    private readonly Dictionary<string, SortedDictionary<string, string>> _snapshots = new();

    public HostStateProbe()
    {
        _absoluteSentinel = Path.GetFullPath(Sentinel);
        // Do not overwrite any file in a developer's working directory.
        using var stream = new FileStream(_absoluteSentinel, FileMode.CreateNew);
        stream.WriteByte(42);
    }

    public void Capture(string phase)
    {
        var state = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["cwd"] = Directory.GetCurrentDirectory(),
            ["relative-file-visible"] = File.Exists(Sentinel).ToString(),
            ["absolute-file-visible"] = File.Exists(_absoluteSentinel).ToString(),
            ["fd-count"] = Directory.EnumerateFileSystemEntries("/proc/self/fd").Count().ToString()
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
            if (phase == "before")
                continue;
            foreach (var pair in baseline)
                if (state.TryGetValue(pair.Key, out var current) && current != pair.Value)
                    Console.WriteLine($"AUDIT-CHANGED {phase} {pair.Key}: {pair.Value} -> {current}");
        }
        // Absolute host I/O must remain possible; relative-path and process-state
        // changes are diagnostic until the remediation milestone.
        if (!File.Exists(_absoluteSentinel) || File.ReadAllBytes(_absoluteSentinel) is not [42])
            throw new InvalidOperationException("Absolute host file I/O was corrupted.");
        File.Delete(_absoluteSentinel);
        Console.WriteLine("PASS: host-state-probes");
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
    [LibraryImport("libc", EntryPoint = "getenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetEnv(string name);

    // Linux x64 struct itimerval consists of two timeval values, each with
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
