using X11WmProbe;

if (args.Contains(AvaloniaStage.ChildArg))
    return AvaloniaStage.RunChild(args);

Options options;
try
{
    options = Options.Parse(args);
}
catch (ArgumentException e)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(Options.Usage);
    return 64;
}
if (options.ShowHelp)
{
    Console.WriteLine(Options.Usage);
    return 0;
}

// Must run before any other Xlib call: the monitor and the repro client use separate threads
X.XInitThreads();
XErrors.Install();
Log.Init(options.LogPath);
Log.Info("probe", $"x11-wm-probe started, log file: {Log.FilePath}");
Log.Info("probe", $"arguments: {string.Join(' ', args)}");

if (options.ListSteps)
{
    using var dummy = new ProcessMonitor();
    foreach (var step in new Repro(new WmMonitor(dummy, 0, 0), 0, false).CreateSteps())
        Log.Info("probe", $"{step.Id}: {step.Description}");
    return 0;
}

using var processes = new ProcessMonitor();
Log.Section("processes");
processes.Start();
foreach (var name in options.WatchNames)
    processes.WatchName(name, "requested with --watch");

using var monitor = new WmMonitor(processes, options.BusyThreshold, options.CheckStormThreshold);
Log.Section("monitor");
if (!monitor.Start())
    return 2;

Log.Info("probe", $"observing the idle desktop for {options.BaselineSeconds} s before the tests");
// The notifications caused by the monitor's own start-up reads must not count as idle traffic
Thread.Sleep(1000);
var baselineEvents = monitor.CheckEventsTotal;
var baselineTotals = monitor.SnapshotAtomTotals();
Thread.Sleep(options.BaselineSeconds * 1000);
Log.Info("probe", $"root PropertyNotify events in the idle {options.BaselineSeconds} s: " +
                  monitor.DescribeAtomDelta(baselineTotals, monitor.SnapshotAtomTotals()));
var baselineCheckRate = options.BaselineSeconds == 0
    ? 0
    : (double)(monitor.CheckEventsTotal - baselineEvents) / options.BaselineSeconds;
Log.Info("probe", $"idle rate of _NET_SUPPORTING_WM_CHECK notifications: {baselineCheckRate:0.0}/s");
if (monitor.InStorm || monitor.StormCount > 0)
    Log.Warn("probe", "there is already a WM restart storm before the tests. The window manager may be crash-looping " +
                      "because of another client. The test results can be wrong.");

var failedSteps = new List<string>();
var findings = new List<string>();
if (options.MonitorOnly)
{
    Log.Info("probe", "monitor-only mode. Press Ctrl+C to stop.");
    var exit = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        exit.Set();
    };
    exit.Wait();
}
else
{
    if (!options.SkipRepro)
    {
        using var repro = new Repro(monitor, options.SettleMs, keepWindows: options.HoldSeconds > 0);
        if (!repro.Opened)
            Log.Alert("repro", "cannot open the X display");
        else
        {
            var steps = repro.CreateSteps();
            if (options.Steps.Count > 0)
            {
                var unknown = options.Steps.Except(steps.Select(s => s.Id)).ToList();
                if (unknown.Count > 0)
                    Log.Warn("probe", "unknown steps: " + string.Join(", ", unknown));
                steps = steps.Where(s => options.Steps.Contains(s.Id)).ToList();
            }
            repro.BaselineCheckRate = baselineCheckRate;
            repro.RunSteps(steps);
            if (options.HoldSeconds > 0)
                repro.Hold(options.HoldSeconds);
            repro.DisconnectWithMappedWindows();
            failedSteps.AddRange(repro.FailedSteps);
            findings.AddRange(repro.Findings);
        }
    }

    if (!options.SkipAvalonia && !AvaloniaStage.Run(monitor, options.AvaloniaPlain, options.AvaloniaTimeoutSeconds))
        failedSteps.Add("avalonia");

    Log.Info("probe", "waiting 2 s for late reactions");
    Thread.Sleep(2000);
}

Log.Section("summary");
foreach (var line in monitor.Summary())
    Log.Info("summary", line);
foreach (var line in processes.Summary())
    Log.Info("summary", line);
if (!options.MonitorOnly)
{
    if (failedSteps.Count == 0)
        Log.Ok("summary", "no step crashed or restarted the window manager");
    else
        Log.Alert("summary", "steps followed by a WM crash, restart or storm: " + string.Join(", ", failedSteps));
    foreach (var finding in findings)
        Log.Alert("summary", "finding: " + finding);
    if (AvaloniaStage.Verdict != null)
    {
        if (AvaloniaStage.VerdictIsProblem)
            Log.Alert("summary", AvaloniaStage.Verdict);
        else
            Log.Ok("summary", AvaloniaStage.Verdict);
    }
}
// A confirmed fix means that the rewrites are known server behavior and the app copes with them
var problems = failedSteps.Count > 0 || findings.Count > 0 || monitor.StormCount > 0
               || (monitor.RewriteSeconds > 0 && !AvaloniaStage.FixConfirmed)
               || processes.TotalRestarts > 0 || AvaloniaStage.VerdictIsProblem;
Log.Info("summary", $"alerts: {Log.AlertCount}. Log file: {Log.FilePath}");
Log.Close();
return problems ? 1 : 0;

internal sealed class Options
{
    public string LogPath = $"x11-wm-probe-{DateTime.Now:yyyyMMdd-HHmmss}.log";
    public List<string> WatchNames = new();
    public HashSet<string> Steps = new();
    public int SettleMs = 1500;
    public int HoldSeconds;
    public int BaselineSeconds = 3;
    public int BusyThreshold = 100;
    public int CheckStormThreshold = 3;
    public int AvaloniaTimeoutSeconds = 60;
    public bool SkipRepro, SkipAvalonia, AvaloniaPlain, MonitorOnly, ListSteps, ShowHelp;

    public const string Usage = """
        x11-wm-probe: checks whether the X11 window manager survives the protocol patterns Avalonia uses.

        Usage: x11-wm-probe [options]

          --log <path>             Log file (default: x11-wm-probe-<time>.log in the current directory)
          --watch <name>           Treat restarts of processes with this name as alerts (repeat for more).
                                   All processes of the current user are tracked; restarts of the window
                                   manager and the compositor are alerts automatically.
          --steps <a,b,...>        Run only these repro steps (see --list-steps)
          --list-steps             Print the repro steps and exit
          --settle <ms>            Wait time after each step (default 1500)
          --hold <seconds>         Keep the windows of all repro steps open (normally each step closes its
                                   windows), then wait this long at the end, to restart the WM by hand
          --baseline <seconds>     Observe the idle desktop before the tests (default 3)
          --storm-threshold <n>    _NET_SUPPORTING_WM_CHECK changes per second that count as a WM restart
                                   storm (default 3)
          --busy-threshold <n>     PropertyNotify per second for one other root atom that is logged as a busy
                                   root window, which is not a failure (default 100)
          --skip-repro             Do not run the Xlib repro steps
          --skip-avalonia          Do not run the Avalonia hello world
          --avalonia-plain         Avalonia hello world only opens and closes, no window state tour
          --avalonia-timeout <s>   Time limit for the Avalonia app (default 60)
          --monitor-only           Only monitor the WM, processes and storms until Ctrl+C
          --help                   Show this text

        Exit code: 0 = no problems, 1 = a WM crash, WM restart storm or process restart was seen.
        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            int Int() => int.TryParse(Value(), out var v) && v >= 0
                ? v
                : throw new ArgumentException($"{args[i]} needs a non-negative number");

            switch (args[i])
            {
                case "--log": o.LogPath = Value(); break;
                case "--watch": o.WatchNames.Add(Value()); break;
                case "--steps":
                    o.Steps.UnionWith(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--list-steps": o.ListSteps = true; break;
                case "--settle": o.SettleMs = Int(); break;
                case "--hold": o.HoldSeconds = Int(); break;
                case "--baseline": o.BaselineSeconds = Int(); break;
                case "--storm-threshold": o.CheckStormThreshold = Int(); break;
                case "--busy-threshold": o.BusyThreshold = Int(); break;
                case "--skip-repro": o.SkipRepro = true; break;
                case "--skip-avalonia": o.SkipAvalonia = true; break;
                case "--avalonia-plain": o.AvaloniaPlain = true; break;
                case "--avalonia-timeout": o.AvaloniaTimeoutSeconds = Int(); break;
                case "--monitor-only": o.MonitorOnly = true; break;
                case "--help" or "-h": o.ShowHelp = true; break;
                default: throw new ArgumentException($"unknown option {args[i]}");
            }
        }
        return o;
    }
}
