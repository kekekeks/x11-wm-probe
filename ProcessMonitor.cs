using System.Runtime.InteropServices;

namespace X11WmProbe;

/// <summary>
/// Tracks all processes of the current user and reports processes that come back under a new PID
/// (same command line), plus a top-like snapshot at the start and a PID diff at the end.
/// </summary>
internal sealed class ProcessMonitor : IDisposable
{
    private sealed record ProcInfo(int Pid, string Comm, string CommandLine, double StartedSecondsAgo, DateTime SeenAt)
    {
        public double AgeSeconds => StartedSecondsAgo + (DateTime.Now - SeenAt).TotalSeconds;
    }

    private sealed class History
    {
        public DateTime? LastExit;
        public int LastExitPid;
        public double LastExitAge;
        public int Restarts;
    }

    // A process that lived shorter than this before it exited is not reported as restarted
    private const double MinRestartUptimeSeconds = 2;
    private static readonly TimeSpan s_restartWindow = TimeSpan.FromSeconds(10);
    private const int CrashLoopRestarts = 3;
    private const double MinSnapshotAgeSeconds = 30;

    private static readonly int s_uid = ReadUid("self") ?? -1;
    private static readonly long s_clockTicks = sysconf(2 /* _SC_CLK_TCK */);

    private readonly Dictionary<int, ProcInfo> _live = new();
    private readonly Dictionary<string, History> _history = new();
    private readonly HashSet<string> _importantNames = new();
    private readonly Dictionary<string, string> _importantReasons = new();
    private readonly Timer _timer;
    private readonly int _intervalMs;
    private readonly object _lock = new();
    private List<ProcInfo> _initialSnapshot = new();
    private int _totalRestarts;

    [DllImport("libc")] private static extern long sysconf(int name);

    public ProcessMonitor(int intervalMs = 250)
    {
        _intervalMs = intervalMs;
        _timer = new Timer(_ => Poll(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public int TotalRestarts
    {
        get
        {
            lock (_lock)
                return _totalRestarts;
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            foreach (var pid in EnumeratePids())
                if (Read(pid) is { } info)
                    _live[pid] = info;
            _initialSnapshot = _live.Values.OrderBy(p => -p.AgeSeconds).ToList();
        }
        Log.Info("process", $"processes of user {s_uid} at start (oldest first):");
        LogSnapshot(_initialSnapshot);
        _timer.Change(_intervalMs, _intervalMs);
    }

    /// <summary>Restarts of processes with this name are alerts, not warnings.</summary>
    public void WatchName(string name, string reason)
    {
        lock (_lock)
        {
            if (!_importantNames.Add(name))
                return;
            _importantReasons[name] = reason;
            var pids = _live.Values.Where(p => p.Comm == name).Select(p => p.Pid).ToList();
            Log.Info("process", $"watching '{name}' ({reason}), running PIDs: " +
                                (pids.Count == 0 ? "none" : string.Join(", ", pids)));
        }
    }

    public void WatchPid(int pid, string reason)
    {
        var name = GetComm(pid);
        if (name == null)
            Log.Warn("process", $"PID {pid} ({reason}) does not exist");
        else
            WatchName(name, reason);
    }

    public static bool IsAlive(int pid) => Directory.Exists($"/proc/{pid}");

    public static string? GetComm(int pid) => ReadText($"/proc/{pid}/comm")?.Trim();

    private static string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return null;
        }
    }

    private static int? ReadUid(string pid)
    {
        var status = ReadText($"/proc/{pid}/status");
        var line = status?.Split('\n').FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal));
        return line != null && int.TryParse(line.Split('\t', StringSplitOptions.RemoveEmptyEntries)[1], out var uid)
            ? uid
            : null;
    }

    private static IEnumerable<int> EnumeratePids()
    {
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
            if (int.TryParse(Path.GetFileName(dir), out var pid))
                yield return pid;
    }

    private static ProcInfo? Read(int pid)
    {
        if (ReadUid(pid.ToString()) != s_uid)
            return null;
        var cmdline = ReadText($"/proc/{pid}/cmdline")?.Replace('\0', ' ').Trim();
        // Kernel threads and zombies have no command line
        if (string.IsNullOrEmpty(cmdline))
            return null;
        var comm = GetComm(pid) ?? "?";
        return new ProcInfo(pid, comm, cmdline, ReadAge(pid), DateTime.Now);
    }

    private static double ReadAge(int pid)
    {
        var stat = ReadText($"/proc/{pid}/stat");
        var uptime = ReadText("/proc/uptime");
        if (stat == null || uptime == null || s_clockTicks <= 0)
            return 0;
        // Fields after the ")" that closes comm start at field 3; starttime is field 22
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        if (fields.Length < 20 || !long.TryParse(fields[19], out var startTicks)
                               || !double.TryParse(uptime.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture,
                                   out var systemUptime))
            return 0;
        return Math.Max(0, systemUptime - (double)startTicks / s_clockTicks);
    }

    private void Poll()
    {
        lock (_lock)
        {
            var current = EnumeratePids().ToHashSet();
            foreach (var gone in _live.Keys.Where(p => !current.Contains(p)).ToList())
            {
                var info = _live[gone];
                _live.Remove(gone);
                var h = HistoryOf(info.CommandLine);
                h.LastExit = DateTime.Now;
                h.LastExitPid = gone;
                h.LastExitAge = info.AgeSeconds;
                if (_importantNames.Contains(info.Comm))
                    Log.Alert("process", $"'{info.Comm}' ({_importantReasons[info.Comm]}) PID {gone} exited after " +
                                         $"{info.AgeSeconds:0.0} s");
            }
            foreach (var pid in current.Where(p => !_live.ContainsKey(p)))
            {
                if (Read(pid) is not { } info)
                    continue;
                _live[pid] = info;
                OnStarted(info);
            }
        }
    }

    private History HistoryOf(string commandLine)
    {
        if (!_history.TryGetValue(commandLine, out var h))
            _history[commandLine] = h = new History();
        return h;
    }

    private void OnStarted(ProcInfo info)
    {
        var h = HistoryOf(info.CommandLine);
        var important = _importantNames.Contains(info.Comm);
        var restarted = h.LastExit is { } exit && DateTime.Now - exit < s_restartWindow
                                               && h.LastExitAge >= MinRestartUptimeSeconds;
        if (!restarted)
        {
            if (important)
                Log.Info("process", $"'{info.Comm}' started as PID {info.Pid}: {info.CommandLine}");
            return;
        }

        h.Restarts++;
        _totalRestarts++;
        var message = $"'{info.Comm}' restarted: PID {h.LastExitPid} (ran {h.LastExitAge:0.0} s) -> PID {info.Pid}, " +
                      $"restart #{h.Restarts}: {Truncate(info.CommandLine)}";
        if (important)
            Log.Alert("process", $"{message} ({_importantReasons[info.Comm]})");
        else if (h.Restarts >= CrashLoopRestarts)
            Log.Alert("process", message + " (crash loop?)");
        else
            Log.Warn("process", message);
    }

    private static string Truncate(string s) => s.Length <= 150 ? s : s[..150] + "...";

    private static void LogSnapshot(IEnumerable<ProcInfo> processes)
    {
        foreach (var p in processes)
            Log.Info("process", $"  {p.Pid,7} {FormatAge(p.AgeSeconds),10}  {Truncate(p.CommandLine)}");
    }

    private static string FormatAge(double seconds) =>
        seconds >= 86400 ? $"{seconds / 86400:0.0}d" :
        seconds >= 3600 ? $"{seconds / 3600:0.0}h" :
        seconds >= 60 ? $"{seconds / 60:0.0}m" : $"{seconds:0.0}s";

    /// <summary>Compares the start snapshot with the processes that run now.</summary>
    public IEnumerable<string> Summary()
    {
        lock (_lock)
        {
            var lines = new List<string>();
            var now = _live.Values.ToLookup(p => p.CommandLine);
            // Short-lived commands that happened to run at the start are noise
            foreach (var group in _initialSnapshot.Where(p => p.StartedSecondsAgo >= MinSnapshotAgeSeconds)
                         .GroupBy(p => p.CommandLine))
            {
                var before = group.Select(p => p.Pid).ToHashSet();
                var after = now[group.Key].Select(p => p.Pid).ToHashSet();
                // Extra instances that started next to the old ones are not restarts
                var lost = before.Except(after).ToList();
                if (lost.Count == 0)
                    continue;
                var replacements = after.Except(before).ToList();
                var comm = group.First().Comm;
                lines.Add(replacements.Count == 0
                    ? $"gone: '{comm}' PID {string.Join(", ", lost)}: {Truncate(group.Key)}"
                    : $"PID changed: '{comm}' {string.Join(", ", lost)} -> {string.Join(", ", replacements)}: " +
                      Truncate(group.Key));
            }
            foreach (var (cmd, h) in _history.Where(h => h.Value.Restarts > 0))
                lines.Add($"restarted {h.Restarts} times: {Truncate(cmd)}");
            if (lines.Count == 0)
                lines.Add("all processes that ran at the start still run with the same PIDs");
            return lines;
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        Poll();
    }
}
