using System.Diagnostics;

namespace X11WmProbe;

internal sealed record WmIdentity(nint SelectionOwner, nint CheckWindow, string? Name, int? Pid)
{
    public static readonly WmIdentity None = new(0, 0, null, null);

    public bool Present => SelectionOwner != 0 || CheckWindow != 0;

    public bool SameWm(WmIdentity other) =>
        SelectionOwner == other.SelectionOwner && CheckWindow == other.CheckWindow
                                               && (Pid == null || other.Pid == null || Pid == other.Pid);

    public override string ToString() => Present
        ? $"'{Name ?? "?"}' (PID {Pid?.ToString() ?? "?"}, WM_S0 owner 0x{SelectionOwner:x}, " +
          $"_NET_SUPPORTING_WM_CHECK 0x{CheckWindow:x})"
        : "no window manager";
}

/// <summary>
/// Watches the root window on its own X connection: WM identity changes and PropertyNotify storms.
/// </summary>
internal sealed class WmMonitor : IDisposable
{
    private readonly ProcessMonitor _processes;
    private readonly int _busyThreshold;
    private readonly Dictionary<string, int> _busyPeaks = new();
    private int _busySeconds;
    private readonly int _checkStormThreshold;
    private readonly ManualResetEventSlim _ready = new();
    private readonly Dictionary<nint, string> _atomNames = new();
    private readonly Dictionary<nint, int> _atomCounts = new();
    private readonly Dictionary<nint, long> _atomTotals = new();
    private readonly object _lock = new();
    private Thread? _thread;
    private volatile bool _stop;
    private nint _d, _root;
    private nint _checkAtom, _wmNameAtom, _utf8Atom, _pidAtom, _wmSelection, _cmSelection, _supportedAtom;
    private WmIdentity _current = WmIdentity.None;
    private bool _identityDirty;
    private int _generation;
    private int _changes;
    private int _changesLoggedThisSecond, _changesSuppressed;
    private const int ChangesLoggedPerSecond = 5;
    private int _checkEventsThisSecond, _createsThisSecond, _destroysThisSecond, _identityChangesThisSecond;
    private long _checkEventsTotal;
    private bool _inRewriteStorm;
    private int _rewriteSeconds, _rewritePeak;
    private long _rewriteEvents;
    private Stopwatch? _rewriteDuration;
    private bool _inStorm;
    private int _stormCount;
    private long _stormEvents;
    private Stopwatch? _stormDuration;

    public WmMonitor(ProcessMonitor processes, int busyThreshold, int checkStormThreshold)
    {
        _processes = processes;
        _busyThreshold = busyThreshold;
        _checkStormThreshold = checkStormThreshold;
    }

    /// <summary>Increments whenever the WM disappears, appears or is replaced.</summary>
    public int Generation => Volatile.Read(ref _generation);

    public int StormCount => Volatile.Read(ref _stormCount);

    /// <summary>All _NET_SUPPORTING_WM_CHECK PropertyNotify events on the root window so far.</summary>
    public long CheckEventsTotal => Interlocked.Read(ref _checkEventsTotal);

    /// <summary>Seconds in which the WM rewrote _NET_SUPPORTING_WM_CHECK often without being replaced.</summary>
    public int RewriteSeconds => Volatile.Read(ref _rewriteSeconds);

    /// <summary>While set, rewrites come from reads that the probe does on purpose and are not counted.</summary>
    public volatile bool ExpectRewrites;

    public bool InStorm
    {
        get
        {
            lock (_lock)
                return _inStorm;
        }
    }

    public WmIdentity Current
    {
        get
        {
            lock (_lock)
                return _current;
        }
    }

    public bool Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "WM monitor" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(10));
        return _d != 0;
    }

    private void Run()
    {
        _d = X.XOpenDisplay(null);
        if (_d == 0)
        {
            Log.Alert("monitor", "cannot open the X display. Is DISPLAY set?");
            _ready.Set();
            return;
        }
        XErrors.Register(_d, "monitor", quiet: true);
        var screen = X.XDefaultScreen(_d);
        _root = X.XRootWindow(_d, screen);
        _checkAtom = Atom("_NET_SUPPORTING_WM_CHECK");
        _wmNameAtom = Atom("_NET_WM_NAME");
        _utf8Atom = Atom("UTF8_STRING");
        _pidAtom = Atom("_NET_WM_PID");
        _wmSelection = Atom("WM_S" + screen);
        _cmSelection = Atom("_NET_WM_CM_S" + screen);
        _supportedAtom = Atom("_NET_SUPPORTED");
        X.XSelectInput(_d, _root, (nint)(X.PropertyChangeMask | X.SubstructureNotifyMask));

        LogEnvironment(screen);
        var initial = Query();
        lock (_lock)
            _current = initial;
        SelectCheckWindow(initial);
        if (initial.Present)
            Log.Info("monitor", $"window manager: {initial}");
        else
            Log.Warn("monitor", "no window manager is running");
        WatchProcesses(initial);
        var compositor = X.XGetSelectionOwner(_d, _cmSelection);
        if (compositor != 0 && X.GetClientPid(_d, compositor) is { } cmPid && cmPid != initial.Pid)
            _processes.WatchPid(cmPid, "compositor");
        _ready.Set();

        var fd = X.XConnectionNumber(_d);
        var clock = Stopwatch.StartNew();
        long nextOwnerCheck = 0, nextQuery = 0, nextSecond = 1000;
        while (!_stop)
        {
            while (X.XPending(_d) != 0)
            {
                X.XNextEvent(_d, out var ev);
                Handle(ref ev);
            }
            var now = clock.ElapsedMilliseconds;
            // The WM properties are read only when something says the WM changed: some X servers (OpenText ETX)
            // rewrite _NET_SUPPORTING_WM_CHECK whenever it is read, so reading it on every notification loops.
            if (now >= nextOwnerCheck)
            {
                if (X.XGetSelectionOwner(_d, _wmSelection) != Current.SelectionOwner)
                    _identityDirty = true;
                nextOwnerCheck = now + 100;
            }
            if (_identityDirty && now >= nextQuery)
            {
                _identityDirty = false;
                CheckIdentity();
                nextQuery = now + 100;
            }
            if (now >= nextSecond)
            {
                EndSecond();
                nextSecond += 1000;
            }
            X.WaitReadable(fd, 50);
        }
        X.XCloseDisplay(_d);
    }

    private void LogEnvironment(int screen)
    {
        Log.Info("monitor", $"DISPLAY={Environment.GetEnvironmentVariable("DISPLAY")}, " +
                            $"XDG_SESSION_TYPE={Environment.GetEnvironmentVariable("XDG_SESSION_TYPE")}, " +
                            $"XDG_CURRENT_DESKTOP={Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")}");
        Log.Info("monitor", $"X server: {X.PtrToString(X.XServerVendor(_d))} release {X.XVendorRelease(_d)}, " +
                            $"screen {screen}");
        var supported = X.GetPropertyLongs(_d, _root, _supportedAtom, X.XA_ATOM);
        if (supported != null)
        {
            var names = supported.Select(AtomName).ToHashSet();
            Log.Info("monitor", $"_NET_SUPPORTED lists {names.Count} atoms. Relevant: " + string.Join(", ",
                new[] { "_NET_WM_SYNC_REQUEST", "_NET_WM_STATE_FOCUSED", "_NET_ACTIVE_WINDOW", "_NET_WM_STATE_HIDDEN",
                        "_NET_FRAME_EXTENTS", "_NET_WM_MOVERESIZE" }
                    .Select(n => n + (names.Contains(n) ? "=yes" : "=no"))));
        }
    }

    private nint Atom(string name) => X.XInternAtom(_d, name, 0);

    private string AtomName(nint atom)
    {
        lock (_atomNames)
        {
            if (_atomNames.TryGetValue(atom, out var name))
                return name;
            // Safe from other threads: XInitThreads makes the display lock itself
            var ptr = X.XGetAtomName(_d, atom);
            name = X.PtrToString(ptr) ?? $"atom {atom}";
            if (ptr != 0)
                X.XFree(ptr);
            return _atomNames[atom] = name;
        }
    }

    /// <summary>Totals of root window PropertyNotify events for each atom, since the start.</summary>
    public Dictionary<nint, long> SnapshotAtomTotals()
    {
        lock (_atomTotals)
            return new Dictionary<nint, long>(_atomTotals);
    }

    /// <summary>Formats the per-atom difference between two snapshots, largest first.</summary>
    public string DescribeAtomDelta(Dictionary<nint, long> before, Dictionary<nint, long> after)
    {
        var delta = after.Select(a => (Atom: a.Key, Count: a.Value - before.GetValueOrDefault(a.Key)))
            .Where(a => a.Count > 0).OrderByDescending(a => a.Count).ToList();
        return delta.Count == 0 ? "none" : string.Join(", ", delta.Select(a => $"{AtomName(a.Atom)}={a.Count}"));
    }

    private void Handle(ref XEvent ev)
    {
        switch (ev.type)
        {
            case X.PropertyNotify when ev.window == _root:
                _atomCounts[ev.property_atom] = _atomCounts.GetValueOrDefault(ev.property_atom) + 1;
                lock (_atomTotals)
                    _atomTotals[ev.property_atom] = _atomTotals.GetValueOrDefault(ev.property_atom) + 1;
                if (_inStorm)
                    _stormEvents++;
                if (ev.property_atom == _checkAtom)
                {
                    _checkEventsThisSecond++;
                    Interlocked.Increment(ref _checkEventsTotal);
                    // A notification only matters when no WM is known. A WM that is replaced or crashes
                    // destroys its check window, and that is handled below.
                    if (!Current.Present)
                        _identityDirty = true;
                }
                break;
            case X.CreateNotify:
                _createsThisSecond++;
                break;
            case X.DestroyNotify:
                _destroysThisSecond++;
                var current = Current;
                if (current.Present && (ev.subwindow == current.CheckWindow || ev.subwindow == current.SelectionOwner))
                {
                    if (_changesLoggedThisSecond < ChangesLoggedPerSecond)
                        Log.Alert("monitor", $"window 0x{ev.subwindow:x} of the window manager was destroyed: " +
                                             "the WM exited or crashed");
                    SetIdentity(WmIdentity.None);
                    _identityDirty = true;
                }
                break;
        }
    }

    private WmIdentity Query()
    {
        var owner = X.XGetSelectionOwner(_d, _wmSelection);
        var check = X.GetPropertyLongs(_d, _root, _checkAtom, X.XA_WINDOW) is [var c, ..] ? c : 0;
        // EWMH: the check window must point to itself, otherwise the property is stale
        if (check != 0 && (X.GetPropertyLongs(_d, check, _checkAtom, X.XA_WINDOW) is not [var self, ..] || self != check))
            check = 0;
        if (owner == 0 && check == 0)
            return WmIdentity.None;
        var name = check != 0 ? X.GetPropertyUtf8(_d, check, _wmNameAtom, _utf8Atom) : null;
        int? pid = check != 0 && X.GetPropertyLongs(_d, check, _pidAtom, X.XA_CARDINAL) is [var p, ..] ? (int)p : null;
        pid ??= X.GetClientPid(_d, owner) ?? X.GetClientPid(_d, check);
        return new WmIdentity(owner, check, name, pid);
    }

    private void CheckIdentity()
    {
        var id = Query();
        var current = Current;
        if (!id.SameWm(current))
            SetIdentity(id);
    }

    private void SetIdentity(WmIdentity id)
    {
        WmIdentity previous;
        lock (_lock)
        {
            previous = _current;
            _current = id;
        }
        Interlocked.Increment(ref _generation);
        _changes++;
        _identityChangesThisSecond++;
        SelectCheckWindow(id);
        if (++_changesLoggedThisSecond > ChangesLoggedPerSecond)
        {
            _changesSuppressed++;
            WatchProcesses(id);
            return;
        }
        if (!id.Present)
            Log.Alert("monitor", $"window manager is gone (was {previous})");
        else if (!previous.Present)
            Log.Alert("monitor", $"window manager (re)appeared: {id}");
        else
            Log.Alert("monitor", $"window manager changed: {previous} -> {id}");

        if (previous.Pid is { } oldPid && oldPid != id.Pid)
            Log.Info("monitor", ProcessMonitor.IsAlive(oldPid)
                ? $"previous WM process {oldPid} is still alive"
                : $"previous WM process {oldPid} is gone (it exited or crashed)");
        WatchProcesses(id);
    }

    /// <summary>Gets DestroyNotify for the check window even when it is not a child of the root window.</summary>
    private void SelectCheckWindow(WmIdentity id)
    {
        if (id.CheckWindow != 0)
            X.XSelectInput(_d, id.CheckWindow, (nint)X.StructureNotifyMask);
    }

    private void WatchProcesses(WmIdentity id)
    {
        if (id.Pid is { } pid)
            _processes.WatchPid(pid, "window manager");
    }

    private void EndSecond()
    {
        var top = string.Join(", ", _atomCounts.OrderByDescending(a => a.Value).Take(5)
            .Select(a => $"{AtomName(a.Key)}={a.Value}"));
        var details = $"PropertyNotify per second on the root window: {top}; " +
                      $"top-level CreateNotify={_createsThisSecond}, DestroyNotify={_destroysThisSecond}";

        // A restart storm needs the WM to really go away and come back. High rates of other root properties are
        // normal bookkeeping of a busy WM or panel (client lists, active window) and only get noted.
        var restartStorm = _identityChangesThisSecond >= 2
                           || (_checkEventsThisSecond >= _checkStormThreshold && _identityChangesThisSecond >= 1);
        var rewriteStorm = !restartStorm && _checkEventsThisSecond >= _checkStormThreshold;
        UpdateRewriteStorm(rewriteStorm, details);
        if (restartStorm)
        {
            lock (_lock)
            {
                if (!_inStorm)
                {
                    _inStorm = true;
                    _stormEvents = _atomCounts.Values.Sum();
                    _stormDuration = Stopwatch.StartNew();
                    Interlocked.Increment(ref _stormCount);
                    Log.Alert("monitor", $"WM restart storm started: the window manager changed " +
                                         $"{_identityChangesThisSecond} times in one second. " + details);
                }
                else
                    Log.Warn("monitor", $"WM restart storm continues ({_stormDuration!.Elapsed.TotalSeconds:0} s). " +
                                        details);
            }
        }
        else
        {
            lock (_lock)
            {
                if (_inStorm)
                {
                    _inStorm = false;
                    Log.Ok("monitor", $"WM restart storm ended after {_stormDuration!.Elapsed.TotalSeconds:0.0} s, " +
                                      $"{_stormEvents} root PropertyNotify events in total");
                }
            }
            var busy = _atomCounts.Where(a => a.Key != _checkAtom && a.Value >= _busyThreshold).ToList();
            // The rewrite storm is reported on its own
            if (busy.Count > 0)
            {
                _busySeconds++;
                foreach (var (atom, count) in busy)
                {
                    var name = AtomName(atom);
                    _busyPeaks[name] = Math.Max(_busyPeaks.GetValueOrDefault(name), count);
                }
                Log.Info("monitor", "busy root window (normal for a busy WM, not a failure). " + details);
            }
        }
        if (_changesSuppressed > 0)
            Log.Alert("monitor", $"{_changesSuppressed} more window manager changes in the last second (not logged " +
                                 $"one by one). Last state: {Current}");
        _changesLoggedThisSecond = _changesSuppressed = 0;
        _atomCounts.Clear();
        _checkEventsThisSecond = _createsThisSecond = _destroysThisSecond = _identityChangesThisSecond = 0;
    }

    private void UpdateRewriteStorm(bool active, string details)
    {
        if (active && ExpectRewrites)
        {
            Log.Info("monitor", $"{_checkEventsThisSecond} _NET_SUPPORTING_WM_CHECK rewrites in the last second, " +
                                "caused by the reads of the probe. " + details);
            return;
        }
        if (active)
        {
            _rewriteSeconds++;
            _rewritePeak = Math.Max(_rewritePeak, _checkEventsThisSecond);
            _rewriteEvents += _checkEventsThisSecond;
            if (!_inRewriteStorm)
            {
                _inRewriteStorm = true;
                _rewriteDuration = Stopwatch.StartNew();
                Log.Alert("monitor", $"the window manager rewrites _NET_SUPPORTING_WM_CHECK ({_checkEventsThisSecond} " +
                                     $"times in one second), but it is still the same WM. A client that re-reads the WM " +
                                     $"properties on every notification gets flooded. " + details);
            }
            else if (_rewriteSeconds % 10 == 0)
                Log.Warn("monitor", $"_NET_SUPPORTING_WM_CHECK rewrites continue " +
                                    $"({_rewriteDuration!.Elapsed.TotalSeconds:0} s). " + details);
        }
        else if (_inRewriteStorm)
        {
            _inRewriteStorm = false;
            Log.Info("monitor", $"_NET_SUPPORTING_WM_CHECK rewrites stopped after " +
                                $"{_rewriteDuration!.Elapsed.TotalSeconds:0} s");
        }
    }

    public IEnumerable<string> Summary() => new[]
    {
        $"window manager changes seen: {_changes}",
        $"WM restart storms (the WM went away and came back repeatedly): {StormCount}",
        $"seconds with >= {_checkStormThreshold} _NET_SUPPORTING_WM_CHECK rewrites by the same WM: {_rewriteSeconds}" +
        (_rewriteSeconds > 0 ? $", peak {_rewritePeak}/s, {_rewriteEvents} rewrites in total" : ""),
        $"seconds with a busy root window (>= {_busyThreshold} PropertyNotify per second for one other atom, " +
        $"not a failure): {_busySeconds}" + (_busyPeaks.Count == 0
            ? ""
            : ", peaks: " + string.Join(", ", _busyPeaks.OrderByDescending(p => p.Value)
                .Select(p => $"{p.Key}={p.Value}/s"))),
        $"window manager now: {Current}"
    };

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(TimeSpan.FromSeconds(5));
    }
}
