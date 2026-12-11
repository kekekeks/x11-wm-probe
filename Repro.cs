using System.Diagnostics;
using System.Text;

namespace X11WmProbe;

internal sealed record ReproStep(string Id, string Description, Action Run);

/// <summary>
/// A plain Xlib client that reproduces, one at a time, the X11 protocol patterns Avalonia uses
/// that are irregular or rare among other toolkits.
/// </summary>
internal sealed class Repro : IDisposable
{
    private sealed class TestWindow
    {
        public required string Name;
        public nint Handle;
        public nint Counter;
        public nint Gc;
        public XSyncValue PendingSync;
        public bool WaitConfigure;
        public uint Width, Height;
    }

    private readonly WmMonitor _monitor;
    private readonly int _settleMs;
    private readonly Dictionary<nint, TestWindow> _windows = new();
    private readonly List<nint> _helperWindows = new();
    private readonly Dictionary<string, nint> _atoms = new();
    private readonly nint _d;
    private readonly nint _root;
    private readonly int _screen;
    private readonly bool _hasSync;
    private readonly XVisualInfo _argb;
    private readonly bool _hasArgb;
    private readonly nint _argbColormap;
    private readonly List<string> _failedSteps = new();
    private readonly List<string> _findings = new();

    /// <summary>_NET_SUPPORTING_WM_CHECK notifications per second while the desktop was idle.</summary>
    public double BaselineCheckRate { get; set; }
    public IReadOnlyList<string> Findings => _findings;
    private bool _closed;
    private readonly bool _keepWindows;
    private readonly List<nint> _createdThisStep = new();

    public IReadOnlyList<string> FailedSteps => _failedSteps;
    public bool Opened => _d != 0;

    /// <param name="keepWindows">Keep the windows of each step open until the end, for a WM restart by hand.</param>
    public Repro(WmMonitor monitor, int settleMs, bool keepWindows)
    {
        _monitor = monitor;
        _settleMs = settleMs;
        _keepWindows = keepWindows;
        _d = X.XOpenDisplay(null);
        if (_d == 0)
            return;
        XErrors.Register(_d, "repro", quiet: false);
        _screen = X.XDefaultScreen(_d);
        _root = X.XRootWindow(_d, _screen);
        try
        {
            _hasSync = X.XSyncQueryExtension(_d, out _, out _) != 0 && X.XSyncInitialize(_d, out _, out _) != 0;
        }
        catch (DllNotFoundException)
        {
            Log.Warn("repro", "libXext is not available, sync counters are disabled");
        }
        _hasArgb = X.XMatchVisualInfo(_d, _screen, 32, 4 /* TrueColor */, out _argb) != 0;
        if (_hasArgb)
            _argbColormap = X.XCreateColormap(_d, _root, _argb.visual, 0);
        Log.Info("repro", $"XSync: {(_hasSync ? "yes" : "no")}, 32-bit ARGB visual: " +
                          (_hasArgb ? $"0x{_argb.visualid:x}" : "no (uses the default visual)"));
    }

    private nint A(string name)
    {
        if (!_atoms.TryGetValue(name, out var atom))
            _atoms[name] = atom = X.XInternAtom(_d, name, 0);
        return atom;
    }

    public List<ReproStep> CreateSteps() => new()
    {
        new("property-read-feedback",
            "Reads each window manager property 20 times and counts the _NET_SUPPORTING_WM_CHECK notifications " +
            "that the reads cause. A server that rewrites the property when it is read sends a client that " +
            "re-reads it on each notification into an endless loop.",
            StepReadFeedback),
        new("notification-read-loop",
            "Reacts to each _NET_SUPPORTING_WM_CHECK notification like Avalonia 12.2 does: 5 property reads at " +
            "once, inside the event loop. Then the same reaction limited to once per 100 ms. 3 s each.",
            StepNotificationReadLoop),
        new("conventional-window",
            "Control: a conventional window (WM_HINTS set, no pre-map messages, one write per property).",
            StepConventional),
        new("no-wm-hints",
            "A window without WM_HINTS. Avalonia sets WM_HINTS only when a window gets disabled.",
            () => Map(Create("no-wm-hints", "No WM_HINTS", wmHints: false))),
        new("premap-state-messages",
            "_NET_WM_STATE and _NET_ACTIVE_WINDOW client messages for windows that are not mapped yet.",
            StepPremapMessages),
        new("empty-net-wm-state",
            "A zero-length _NET_WM_STATE property written by the client before map.",
            StepEmptyNetWmState),
        new("hints-churn",
            "Many WM_NORMAL_HINTS and _MOTIF_WM_HINTS rewrites before and after map.",
            StepHintsChurn),
        new("utf8-in-string-wm-name",
            "WM_NAME of type STRING that contains UTF-8 bytes (ICCCM says Latin-1), plus a long title.",
            StepUtf8WmName),
        new("big-icon",
            "A single 128x128 _NET_WM_ICON (a 64 KB property).",
            () => Map(Create("big-icon", "Big icon", icon: true))),
        new("helper-windows",
            "Four unmapped, not override-redirect 1x1 top-level windows with no properties. They stay alive.",
            StepHelperWindows),
        new("state-tour",
            "Avalonia's maximize / fullscreen / normal message sequences, including requests to remove " +
            "_NET_WM_STATE_HIDDEN and _NET_ACTIVE_WINDOW with timestamp 0.",
            StepStateTour),
        new("minimize-restore",
            "Minimize with WM_CHANGE_STATE, then restore the Avalonia way: write _NET_WM_STATE directly " +
            "while the window is iconic, send messages, map, activate.",
            StepMinimizeRestore),
        new("modal-dialog",
            "Owner disabled with WM_HINTS input=False and min=max size, transient dialog, then the dialog " +
            "closes: sync counter destroyed first, window destroyed while mapped.",
            StepModalDialog),
        new("destroy-mapped",
            "Destroy the sync counter, then destroy a mapped, managed window without unmapping it.",
            StepDestroyMapped),
        new("map-destroy-race",
            "Map a window and destroy it at once, before the WM can manage it (20 times).",
            StepMapDestroyRace),
        new("hide-show",
            "Unmap with a synthetic UnmapNotify (ICCCM withdraw), then map again.",
            StepHideShow),
        new("override-redirect-popup",
            "An override-redirect popup that still has WM_PROTOCOLS and a sync counter, moved and resized " +
            "with two separate requests.",
            StepPopup),
        new("sync-without-counter",
            "_NET_WM_SYNC_REQUEST in WM_PROTOCOLS but no _NET_WM_SYNC_REQUEST_COUNTER property.",
            () => Map(Create("sync-without-counter", "Sync without counter", syncCounter: false))),
        new("avalonia-like-window",
            "The full window creation sequence of an Avalonia window, as recorded with xtrace.",
            () => Map(CreateAvaloniaLike("avalonia-like", "Avalonia-like window"))),
    };

    public void RunSteps(IEnumerable<ReproStep> steps)
    {
        foreach (var step in steps)
        {
            Log.Section($"repro step '{step.Id}'");
            Log.Info("repro", step.Description);
            var generation = _monitor.Generation;
            var storms = _monitor.StormCount;
            var errors = XErrors.Count(_d);
            var checkEvents = _monitor.CheckEventsTotal;
            var clock = Stopwatch.StartNew();
            _createdThisStep.Clear();
            try
            {
                step.Run();
                X.XFlush(_d);
            }
            catch (Exception e)
            {
                Log.Warn("repro", $"step threw: {e}");
            }
            Pump(_settleMs);
            if (!_keepWindows)
                CloseStepWindows();
            X.XSync(_d, 0);
            ReportCheckRewrites(_monitor.CheckEventsTotal - checkEvents, clock.Elapsed.TotalSeconds);
            var newErrors = XErrors.Count(_d) - errors;
            if (newErrors > 0)
                Log.Info("repro", $"the step caused {newErrors} X errors on the repro connection");
            if (_monitor.Generation != generation || _monitor.StormCount != storms || _monitor.InStorm)
            {
                _failedSteps.Add(step.Id);
                Log.Alert("repro", $"step '{step.Id}': the window manager changed, crashed or caused a storm. " +
                                   $"WM now: {_monitor.Current}");
                WaitForWmToSettle();
            }
            else
                Log.Ok("repro", $"step '{step.Id}': the window manager survived ({_monitor.Current.Name ?? "?"})");
        }
    }

    private void ReportCheckRewrites(long count, double seconds)
    {
        if (count == 0)
            return;
        var rate = count / seconds;
        var message = $"the server sent {count} _NET_SUPPORTING_WM_CHECK notifications during this step " +
                      $"({rate:0.0}/s, idle rate {BaselineCheckRate:0.0}/s)";
        if (rate > Math.Max(10, BaselineCheckRate * 3))
            Log.Warn("repro", message + ". This step makes the WM rewrite the property.");
        else
            Log.Info("repro", message);
    }

    private void StepReadFeedback()
    {
        var check = _monitor.Current.CheckWindow;
        var checkAtom = A("_NET_SUPPORTING_WM_CHECK");
        var probes = new List<(string Label, Action Read)>
        {
            ("GetProperty _NET_SUPPORTING_WM_CHECK on the root, any type, full length",
                () => X.ReadPropertyRaw(_d, _root, checkAtom, 0, 0x7fffffff)),
            ("GetProperty _NET_SUPPORTING_WM_CHECK on the root, type WINDOW, 8 units (Avalonia's request)",
                () => X.ReadPropertyRaw(_d, _root, checkAtom, X.XA_WINDOW, 8)),
            ("GetProperty _NET_SUPPORTING_WM_CHECK on the root, length 0 (type and size only)",
                () => X.ReadPropertyRaw(_d, _root, checkAtom, 0, 0)),
            ("GetProperty _NET_SUPPORTING_WM_CHECK on the root, wrong type ATOM (no data returned)",
                () => X.ReadPropertyRaw(_d, _root, checkAtom, X.XA_ATOM, 8)),
            ("ListProperties on the root", () => X.ListProperties(_d, _root)),
        };
        if (check != 0)
        {
            probes.Add(("GetProperty _NET_SUPPORTING_WM_CHECK on the check window",
                () => X.ReadPropertyRaw(_d, check, checkAtom, 0, 0x7fffffff)));
            probes.Add(("GetProperty _NET_WM_NAME on the check window",
                () => X.ReadPropertyRaw(_d, check, A("_NET_WM_NAME"), 0, 0x7fffffff)));
            probes.Add(("ListProperties on the check window", () => X.ListProperties(_d, check)));
        }
        else
            Log.Warn("repro", "no _NET_SUPPORTING_WM_CHECK window is known, the check window is not tested");
        foreach (var name in new[] { "_NET_SUPPORTED", "_NET_ACTIVE_WINDOW", "_NET_WORKAREA", "_NET_CLIENT_LIST",
                                     "_NET_CURRENT_DESKTOP", "_NET_NUMBER_OF_DESKTOPS" })
        {
            var atom = A(name);
            probes.Add(($"GetProperty {name} on the root", () => X.ReadPropertyRaw(_d, _root, atom, 0, 0x7fffffff)));
        }

        const int reads = 20;
        foreach (var (label, read) in probes)
        {
            Pump(300);
            var idleStart = _monitor.CheckEventsTotal;
            Pump(500);
            var idlePerSecond = (_monitor.CheckEventsTotal - idleStart) * 2.0;

            var totalsBefore = _monitor.SnapshotAtomTotals();
            var before = _monitor.CheckEventsTotal;
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < reads; i++)
                read();
            Pump(400);
            var count = _monitor.CheckEventsTotal - before;
            var perRead = Math.Max(0, count - idlePerSecond * clock.Elapsed.TotalSeconds) / reads;
            var allAtoms = _monitor.DescribeAtomDelta(totalsBefore, _monitor.SnapshotAtomTotals());
            var message = $"{label}, {reads} times: {perRead:0.00} _NET_SUPPORTING_WM_CHECK notifications per read " +
                          $"(idle {idlePerSecond:0}/s). All root PropertyNotify events: {allAtoms}";
            if (perRead >= 0.5)
            {
                Log.Alert("repro", message);
                _findings.Add($"{label}: {perRead:0.0} _NET_SUPPORTING_WM_CHECK notifications per read");
            }
            else
                Log.Ok("repro", message);
        }
    }

    /// <summary>The reads Avalonia 12.2 does for each notification (OnNewWindowManager plus the active window requery).</summary>
    private void ReactLikeAvalonia()
    {
        var checkAtom = A("_NET_SUPPORTING_WM_CHECK");
        var wm = X.GetPropertyLongs(_d, _root, checkAtom, X.XA_WINDOW) is [var c, ..] ? c : 0;
        if (wm != 0 && X.GetPropertyLongs(_d, wm, checkAtom, X.XA_WINDOW) is [var self, ..] && self == wm)
        {
            X.ReadProperty(_d, _root, A("_NET_SUPPORTED"));
            X.ReadProperty(_d, wm, A("_NET_WM_NAME"));
        }
        X.ReadProperty(_d, _root, A("_NET_ACTIVE_WINDOW"));
    }

    private void StepNotificationReadLoop()
    {
        RunReadLoop("immediate, like Avalonia 12.2", 0);
        Pump(1500);
        RunReadLoop("at most once per 100 ms", 100);
    }

    private void RunReadLoop(string label, int minIntervalMs)
    {
        const double seconds = 3;
        var checkAtom = A("_NET_SUPPORTING_WM_CHECK");
        X.XSelectInput(_d, _root, (nint)X.PropertyChangeMask);
        X.XSync(_d, 0);
        var before = _monitor.CheckEventsTotal;
        var clock = Stopwatch.StartNew();
        var fd = X.XConnectionNumber(_d);
        var reactions = 0;
        var pending = true;
        var lastReaction = double.NegativeInfinity;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            // Like Avalonia's event drain loop: it only ends when the queue is empty, so check the clock inside
            while (X.XPending(_d) != 0 && clock.Elapsed.TotalSeconds < seconds)
            {
                X.XNextEvent(_d, out var ev);
                if (ev.type == X.PropertyNotify && ev.window == _root)
                {
                    if (ev.property_atom != checkAtom)
                        continue;
                    if (minIntervalMs == 0)
                    {
                        ReactLikeAvalonia();
                        reactions++;
                    }
                    else
                        pending = true;
                }
                else
                    Handle(ref ev);
            }
            var now = clock.Elapsed.TotalMilliseconds;
            if (pending && now - lastReaction >= minIntervalMs)
            {
                pending = false;
                lastReaction = now;
                ReactLikeAvalonia();
                reactions++;
            }
            X.WaitReadable(fd, 10);
        }
        X.XSelectInput(_d, _root, 0);
        X.XSync(_d, 0);
        var elapsed = clock.Elapsed.TotalSeconds;
        var count = _monitor.CheckEventsTotal - before;
        var rate = count / elapsed;
        var message = $"read loop ({label}): {reactions} reactions, {count} _NET_SUPPORTING_WM_CHECK " +
                      $"notifications in {elapsed:0.0} s ({rate:0.0}/s, idle rate {BaselineCheckRate:0.0}/s)";
        if (rate > Math.Max(100, BaselineCheckRate * 10))
        {
            Log.Alert("repro", message + ". The reads feed the notifications: this is the loop that hangs Avalonia.");
            _findings.Add($"reacting to _NET_SUPPORTING_WM_CHECK notifications with reads ({label}) drives them " +
                          $"to {rate:0}/s");
        }
        else
            Log.Ok("repro", message);
        // Let the notifications that are still in flight arrive before the next measurement
        Pump(500);
    }

    /// <summary>Closes the windows the step left open, the conventional way: unmap, then destroy.</summary>
    private void CloseStepWindows()
    {
        var open = _createdThisStep.Where(_windows.ContainsKey).ToList();
        if (open.Count == 0)
            return;
        Log.Info("repro", $"closing {open.Count} window(s) of this step: unmap, then destroy");
        foreach (var w in open)
            X.XUnmapWindow(_d, w);
        X.XFlush(_d);
        Pump(300);
        foreach (var w in open)
        {
            if (!_windows.Remove(w, out var tw))
                continue;
            X.XDestroyWindow(_d, w);
            if (tw.Counter != 0)
                X.XSyncDestroyCounter(_d, tw.Counter);
        }
        X.XFlush(_d);
        Pump(500);
    }

    private void WaitForWmToSettle()
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(15))
        {
            var generation = _monitor.Generation;
            Pump(2000);
            if (_monitor.Generation == generation && !_monitor.InStorm)
                return;
        }
        Log.Warn("repro", "the window manager did not settle in 15 s, the next steps can be affected");
    }

    /// <summary>Keeps the client and all its windows alive so the WM can be restarted by hand.</summary>
    public void Hold(int seconds)
    {
        Log.Section($"hold for {seconds} s");
        Log.Info("repro", $"all repro windows stay alive now. Restart the window manager to test how it adopts " +
                          $"them ({_windows.Count} managed windows, {_helperWindows.Count} helper windows).");
        var generation = _monitor.Generation;
        Pump(seconds * 1000);
        var changes = _monitor.Generation - generation;
        if (changes > 0)
        {
            _failedSteps.Add("hold");
            Log.Alert("repro", $"the window manager changed {changes} times during the hold. WM now: {_monitor.Current}");
        }
        else
            Log.Ok("repro", "hold ended, the window manager did not change");
    }

    /// <summary>Disconnects with windows still mapped, as an Avalonia app does when it exits.</summary>
    public void DisconnectWithMappedWindows()
    {
        Log.Section("repro step 'client-disconnect'");
        var generation = _monitor.Generation;
        if (_windows.Count == 0)
        {
            Map(CreateAvaloniaLike("disconnect", "Disconnect with mapped window"));
            Pump(_settleMs);
        }
        Log.Info("repro", $"closing the X connection with {_windows.Count} windows and {_helperWindows.Count} " +
                          "helper windows still alive. The server destroys them.");
        X.XCloseDisplay(_d);
        _closed = true;
        _windows.Clear();
        Thread.Sleep(_settleMs);
        if (_monitor.Generation != generation || _monitor.InStorm)
        {
            _failedSteps.Add("client-disconnect");
            Log.Alert("repro", $"the window manager changed or crashed after the disconnect. WM now: {_monitor.Current}");
        }
        else
            Log.Ok("repro", "step 'client-disconnect': the window manager survived");
    }

    // ---------------- event handling ----------------

    private void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        var fd = X.XConnectionNumber(_d);
        while (true)
        {
            while (X.XPending(_d) != 0)
            {
                X.XNextEvent(_d, out var ev);
                Handle(ref ev);
            }
            var left = ms - (int)sw.ElapsedMilliseconds;
            if (left <= 0)
                break;
            X.WaitReadable(fd, Math.Min(left, 50));
        }
    }

    private void Handle(ref XEvent ev)
    {
        var handle = ev.type is X.ConfigureNotify or X.MapNotify or X.UnmapNotify or X.ReparentNotify or X.DestroyNotify
            ? ev.subwindow
            : ev.window;
        if (!_windows.TryGetValue(handle, out var w))
            return;
        switch (ev.type)
        {
            case X.Expose:
                Paint(w);
                break;
            case X.ConfigureNotify:
                w.Width = (uint)ev.configure_width;
                w.Height = (uint)ev.configure_height;
                if (w.WaitConfigure && w.Counter != 0)
                {
                    w.WaitConfigure = false;
                    Paint(w);
                    X.XSyncSetCounter(_d, w.Counter, w.PendingSync);
                }
                break;
            case X.ReparentNotify:
                Log.Info("x11-event", $"'{w.Name}' reparented to 0x{ev.reparent_parent:x}");
                break;
            case X.MapNotify:
                Log.Info("x11-event", $"'{w.Name}' mapped");
                break;
            case X.UnmapNotify:
                Log.Info("x11-event", $"'{w.Name}' unmapped{(ev.send_event != 0 ? " (synthetic)" : "")}");
                break;
            case X.DestroyNotify:
                _windows.Remove(handle);
                break;
            case X.ClientMessage when ev.message_type == A("WM_PROTOCOLS"):
                if (ev.l0 == A("_NET_WM_SYNC_REQUEST"))
                {
                    w.PendingSync = new XSyncValue { lo = (uint)ev.l2, hi = (int)ev.l3 };
                    w.WaitConfigure = true;
                }
                else if (ev.l0 == A("WM_DELETE_WINDOW"))
                    Log.Info("x11-event", $"the WM asked to close '{w.Name}' (ignored)");
                else if (ev.l0 == A("WM_TAKE_FOCUS"))
                    Log.Info("x11-event", $"WM_TAKE_FOCUS for '{w.Name}'");
                break;
        }
    }

    private void Paint(TestWindow w)
    {
        if (w.Gc == 0)
        {
            w.Gc = X.XCreateGC(_d, w.Handle, 0, 0);
            X.XSetForeground(_d, w.Gc, 0xff2b5797);
        }
        X.XFillRectangle(_d, w.Handle, w.Gc, 0, 0, Math.Max(w.Width, 1), Math.Max(w.Height, 1));
    }

    // ---------------- window construction ----------------

    private static nint[] NormalHints(long flags, int minW = 1, int minH = 1, int maxW = 0, int maxH = 0) => new nint[]
    {
        (nint)flags, 0, 0, 0, 0, minW, minH, maxW, maxH, 1, 1, 0, 0, 0, 0, 0, 0, 0
    };

    private const long PMinSize = 1 << 4, PMaxSize = 1 << 5, PResizeInc = 1 << 6, PPosition = 1 << 2, PSize = 1 << 3;

    private static readonly nint[] s_motifNormal = { 3, 0x3e, 0x7e, 0, 0 };

    private void SetLongs(nint window, string property, nint type, params nint[] data) =>
        X.XChangeProperty(_d, window, A(property), type, 32, X.PropModeReplace, data, data.Length);

    private void SetNormalHints(nint window, nint[] hints) =>
        X.XChangeProperty(_d, window, X.XA_WM_NORMAL_HINTS, X.XA_WM_SIZE_HINTS, 32, X.PropModeReplace, hints,
            hints.Length);

    private void SetMotif(nint window, nint[] motif) => SetLongs(window, "_MOTIF_WM_HINTS", A("_MOTIF_WM_HINTS"), motif);

    private void SetWmHints(nint window, bool input) =>
        X.XChangeProperty(_d, window, X.XA_WM_HINTS, X.XA_WM_HINTS, 32, X.PropModeReplace,
            new nint[] { 1 | 2 /* InputHint | StateHint */, input ? 1 : 0, 1 /* NormalState */, 0, 0, 0, 0, 0, 0 }, 9);

    private void SetTitle(nint window, string title, bool utf8InString)
    {
        var utf8 = Encoding.UTF8.GetBytes(title);
        X.XChangeProperty(_d, window, A("_NET_WM_NAME"), A("UTF8_STRING"), 8, X.PropModeReplace, utf8, utf8.Length);
        var str = utf8InString ? utf8 : Encoding.Latin1.GetBytes(title);
        X.XChangeProperty(_d, window, 39 /* WM_NAME */, X.XA_STRING, 8, X.PropModeReplace, str, str.Length);
    }

    private void SetEmptyNetWmState(nint window) =>
        X.XChangeProperty(_d, window, A("_NET_WM_STATE"), X.XA_ATOM, 32, X.PropModeReplace, Array.Empty<nint>(), 0);

    private void SendNetWm(nint window, string messageType, nint l0, nint l1 = 0, nint l2 = 0, nint l3 = 0, nint l4 = 0)
    {
        var ev = new XEvent
        {
            type = X.ClientMessage,
            send_event = 1,
            window = window,
            message_type = A(messageType),
            format = 32,
            l0 = l0, l1 = l1, l2 = l2, l3 = l3, l4 = l4
        };
        X.XSendEvent(_d, _root, 0, (nint)(X.SubstructureRedirectMask | X.SubstructureNotifyMask), ref ev);
    }

    /// <summary>A _NET_WM_STATE request the way Avalonia sends it: source indication 0.</summary>
    private void NetWmState(nint window, bool add, string atom1, string? atom2 = null) =>
        SendNetWm(window, "_NET_WM_STATE", add ? 1 : 0, A(atom1), atom2 == null ? 0 : A(atom2));

    private void Activate(nint window) => SendNetWm(window, "_NET_ACTIVE_WINDOW", 1, 0, 0);

    private nint CreateRaw(string name, uint width, uint height, bool overrideRedirect)
    {
        var attrs = new XSetWindowAttributes
        {
            bit_gravity = 1,
            win_gravity = 1,
            backing_store = 1,
            override_redirect = overrideRedirect ? 1 : 0,
            event_mask = (nint)(X.KeyPressMask | X.KeyReleaseMask | X.KeymapStateMask | X.ExposureMask |
                                X.VisibilityChangeMask | X.StructureNotifyMask | X.SubstructureNotifyMask |
                                X.FocusChangeMask | X.PropertyChangeMask | X.ColormapChangeMask),
            colormap = _argbColormap
        };
        var mask = X.CWBackPixmap | X.CWBackPixel | X.CWBorderPixel | X.CWBitGravity | X.CWWinGravity |
                   X.CWBackingStore | X.CWEventMask | (overrideRedirect ? X.CWOverrideRedirect : 0);
        nint handle;
        if (_hasArgb)
            handle = X.XCreateWindow(_d, _root, 10, 10, width, height, 0, 32, 1, _argb.visual, mask | X.CWColormap,
                ref attrs);
        else
            handle = X.XCreateWindow(_d, _root, 10, 10, width, height, 0, 0, 1, 0, mask, ref attrs);
        _windows[handle] = new TestWindow { Name = name, Handle = handle, Width = width, Height = height };
        _createdThisStep.Add(handle);
        Log.Info("repro", $"created '{name}' as 0x{handle:x}");
        return handle;
    }

    private nint Create(string name, string title, bool wmHints = true, bool icon = false, bool syncCounter = true,
        bool overrideRedirect = false, uint width = 480, uint height = 320)
    {
        var w = CreateRaw(name, width, height, overrideRedirect);
        SetLongs(w, "_NET_WM_PID", X.XA_CARDINAL, Environment.ProcessId);
        SetLongs(w, "_NET_WM_WINDOW_TYPE", X.XA_ATOM, A("_NET_WM_WINDOW_TYPE_NORMAL"));
        var cls = Encoding.ASCII.GetBytes("x11-wm-probe\0X11WmProbe\0");
        X.XChangeProperty(_d, w, 67 /* WM_CLASS */, X.XA_STRING, 8, X.PropModeReplace, cls, cls.Length);
        SetNormalHints(w, NormalHints(PMinSize | PResizeInc));
        SetMotif(w, s_motifNormal);
        if (wmHints)
            SetWmHints(w, true);
        SetTitle(w, title, utf8InString: false);
        AddSyncProtocol(w, syncCounter);
        if (icon)
            SetIcon(w);
        return w;
    }

    private void AddSyncProtocol(nint w, bool withCounter)
    {
        SetLongs(w, "WM_PROTOCOLS", X.XA_ATOM, A("WM_DELETE_WINDOW"), A("_NET_WM_SYNC_REQUEST"));
        if (!withCounter || !_hasSync)
            return;
        var counter = X.XSyncCreateCounter(_d, default);
        _windows[w].Counter = counter;
        SetLongs(w, "_NET_WM_SYNC_REQUEST_COUNTER", X.XA_CARDINAL, counter);
    }

    private void SetIcon(nint w)
    {
        const int size = 128;
        var data = new nint[2 + size * size];
        data[0] = size;
        data[1] = size;
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
            data[2 + y * size + x] = (nint)(0xff000000u | (uint)(x * 2) << 16 | (uint)(y * 2) << 8 | 0x80);
        SetLongs(w, "_NET_WM_ICON", X.XA_CARDINAL, data);
    }

    /// <summary>The exact window creation sequence Avalonia 12 sends (recorded with xtrace).</summary>
    private nint CreateAvaloniaLike(string name, string title, nint transientFor = 0)
    {
        var w = CreateRaw(name, 1440, 756, false);
        SetLongs(w, "_NET_WM_PID", X.XA_CARDINAL, Environment.ProcessId);
        var host = Encoding.ASCII.GetBytes(Environment.MachineName);
        X.XChangeProperty(_d, w, 36 /* WM_CLIENT_MACHINE */, X.XA_STRING, 8, X.PropModeReplace, host, host.Length);
        SetLongs(w, "WM_PROTOCOLS", X.XA_ATOM, A("WM_DELETE_WINDOW"));
        SetLongs(w, "_NET_WM_WINDOW_TYPE", X.XA_ATOM, A("_NET_WM_WINDOW_TYPE_NORMAL"));
        var cls = Encoding.ASCII.GetBytes("x11-wm-probe\0x11-wm-probe\0");
        X.XChangeProperty(_d, w, 67 /* WM_CLASS */, X.XA_STRING, 8, X.PropModeReplace, cls, cls.Length);
        var hints = NormalHints(PMinSize | PResizeInc);
        SetNormalHints(w, hints);
        SetMotif(w, s_motifNormal);
        SetNormalHints(w, hints);
        AddSyncProtocol(w, true);
        SetLongs(w, "XdndAware", X.XA_ATOM, 5);
        // Topmost = false while unmapped: property write plus a client message
        SetEmptyNetWmState(w);
        NetWmState(w, false, "_NET_WM_STATE_ABOVE");
        SetTitle(w, "Window", utf8InString: true);
        SetNormalHints(w, hints);
        SetMotif(w, s_motifNormal);
        SetNormalHints(w, hints);
        SetNormalHints(w, hints);
        SetMotif(w, s_motifNormal);
        SetNormalHints(w, hints);
        SetMotif(w, s_motifNormal);
        // ShowInTaskbar = true while unmapped
        SetEmptyNetWmState(w);
        NetWmState(w, false, "_NET_WM_STATE_SKIP_TASKBAR");
        for (var i = 0; i < 4; i++)
            SetNormalHints(w, hints);
        SetIcon(w);
        if (transientFor != 0)
            SetLongs(w, "WM_TRANSIENT_FOR", X.XA_WINDOW, transientFor);
        SetTitle(w, title, utf8InString: true);
        X.XResizeWindow(_d, w, 640, 420);
        return w;
    }

    private void Map(nint w)
    {
        X.XMapWindow(_d, w);
        X.XFlush(_d);
    }

    // ---------------- steps ----------------

    private void StepConventional()
    {
        var w = CreateRaw("conventional", 480, 320, false);
        SetLongs(w, "_NET_WM_PID", X.XA_CARDINAL, Environment.ProcessId);
        SetLongs(w, "WM_PROTOCOLS", X.XA_ATOM, A("WM_DELETE_WINDOW"));
        SetLongs(w, "_NET_WM_WINDOW_TYPE", X.XA_ATOM, A("_NET_WM_WINDOW_TYPE_NORMAL"));
        SetNormalHints(w, NormalHints(PMinSize));
        SetWmHints(w, true);
        SetTitle(w, "Conventional window", utf8InString: false);
        Map(w);
        Pump(_settleMs);
        X.XUnmapWindow(_d, w);
        Pump(300);
        X.XDestroyWindow(_d, w);
        _windows.Remove(w);
    }

    private void StepPremapMessages()
    {
        var never = Create("never-mapped", "Never mapped");
        NetWmState(never, true, "_NET_WM_STATE_MAXIMIZED_VERT", "_NET_WM_STATE_MAXIMIZED_HORZ");
        NetWmState(never, false, "_NET_WM_STATE_HIDDEN");
        Activate(never);
        var w = Create("premap-messages", "Pre-map state messages");
        NetWmState(w, false, "_NET_WM_STATE_ABOVE");
        NetWmState(w, false, "_NET_WM_STATE_SKIP_TASKBAR");
        Map(w);
    }

    private void StepEmptyNetWmState()
    {
        var w = Create("empty-net-wm-state", "Empty _NET_WM_STATE");
        SetEmptyNetWmState(w);
        Map(w);
    }

    private void StepHintsChurn()
    {
        var w = Create("hints-churn", "Hints churn");
        for (var i = 0; i < 10; i++)
        {
            SetNormalHints(w, NormalHints(PMinSize | PResizeInc));
            SetMotif(w, s_motifNormal);
        }
        Map(w);
        Pump(_settleMs);
        for (var i = 0; i < 50; i++)
        {
            SetNormalHints(w, NormalHints(PMinSize | PMaxSize | PResizeInc, 480, 320, 480, 320));
            SetMotif(w, new nint[] { 3, 0x2c, 0x3a, 0, 0 });
            SetNormalHints(w, NormalHints(PMinSize | PResizeInc | PPosition | PSize));
            SetMotif(w, s_motifNormal);
        }
    }

    private void StepUtf8WmName()
    {
        var w = Create("utf8-name", "x");
        SetTitle(w, "Тест 🎉 ‮ mixed direction ‬ 中文 " + new string('я', 300), utf8InString: true);
        Map(w);
        Pump(_settleMs);
        SetTitle(w, "", utf8InString: true);
    }

    private void StepHelperWindows()
    {
        for (var i = 0; i < 4; i++)
        {
            var h = X.XCreateSimpleWindow(_d, _root, 0, 0, 1, 1, 0, 0, 0);
            _helperWindows.Add(h);
            Log.Info("repro", $"created helper window 0x{h:x}");
        }
    }

    private void SetMaximized(nint w)
    {
        NetWmState(w, false, "_NET_WM_STATE_HIDDEN");
        NetWmState(w, false, "_NET_WM_STATE_FULLSCREEN");
        NetWmState(w, true, "_NET_WM_STATE_MAXIMIZED_VERT", "_NET_WM_STATE_MAXIMIZED_HORZ");
        Activate(w);
    }

    private void SetFullScreen(nint w)
    {
        NetWmState(w, false, "_NET_WM_STATE_HIDDEN");
        NetWmState(w, true, "_NET_WM_STATE_FULLSCREEN");
        NetWmState(w, false, "_NET_WM_STATE_MAXIMIZED_VERT", "_NET_WM_STATE_MAXIMIZED_HORZ");
        Activate(w);
    }

    private void SetNormal(nint w)
    {
        NetWmState(w, false, "_NET_WM_STATE_HIDDEN");
        NetWmState(w, false, "_NET_WM_STATE_FULLSCREEN");
        NetWmState(w, false, "_NET_WM_STATE_MAXIMIZED_VERT", "_NET_WM_STATE_MAXIMIZED_HORZ");
        Activate(w);
    }

    private void StepStateTour()
    {
        var w = Create("state-tour", "State tour");
        Map(w);
        Pump(_settleMs);
        foreach (var (label, action) in new (string, Action<nint>)[]
                 {
                     ("maximized", SetMaximized), ("normal", SetNormal), ("fullscreen", SetFullScreen),
                     ("normal", SetNormal), ("maximized", SetMaximized), ("fullscreen", SetFullScreen),
                     ("normal", SetNormal)
                 })
        {
            Log.Info("repro", $"-> {label}");
            action(w);
            X.XFlush(_d);
            Pump(400);
        }
        Log.Info("repro", "-> topmost on/off, taskbar off/on");
        NetWmState(w, true, "_NET_WM_STATE_ABOVE");
        NetWmState(w, false, "_NET_WM_STATE_ABOVE");
        NetWmState(w, true, "_NET_WM_STATE_SKIP_TASKBAR");
        NetWmState(w, false, "_NET_WM_STATE_SKIP_TASKBAR");
    }

    private void RestoreFromIconicLikeAvalonia(nint w)
    {
        // Avalonia treats the iconic window as unmapped and writes _NET_WM_STATE itself
        foreach (var atoms in new[]
                 {
                     new[] { "_NET_WM_STATE_HIDDEN" }, new[] { "_NET_WM_STATE_FULLSCREEN" },
                     new[] { "_NET_WM_STATE_MAXIMIZED_VERT", "_NET_WM_STATE_MAXIMIZED_HORZ" }
                 })
        {
            var current = X.GetPropertyLongs(_d, w, A("_NET_WM_STATE"), X.XA_ATOM) ?? Array.Empty<nint>();
            var remaining = current.Where(a => !atoms.Select(A).Contains(a)).ToArray();
            X.XChangeProperty(_d, w, A("_NET_WM_STATE"), X.XA_ATOM, 32, X.PropModeReplace, remaining, remaining.Length);
            NetWmState(w, false, atoms[0], atoms.Length > 1 ? atoms[1] : null);
        }
        X.XMapWindow(_d, w);
        Activate(w);
        X.XFlush(_d);
    }

    private void StepMinimizeRestore()
    {
        var w = Create("minimize-restore", "Minimize and restore");
        Map(w);
        Pump(_settleMs);
        for (var i = 0; i < 3; i++)
        {
            Log.Info("repro", "-> minimize (WM_CHANGE_STATE IconicState)");
            SendNetWm(w, "WM_CHANGE_STATE", 3);
            X.XFlush(_d);
            Pump(800);
            Log.Info("repro", "-> restore, Avalonia style");
            RestoreFromIconicLikeAvalonia(w);
            Pump(800);
        }
        Log.Info("repro", "-> minimize and keep the window iconic");
        SendNetWm(w, "WM_CHANGE_STATE", 3);
    }

    private void StepModalDialog()
    {
        var owner = Create("modal-owner", "Modal owner");
        Map(owner);
        Pump(_settleMs);

        var dialog = CreateAvaloniaLike("modal-dialog", "Modal dialog");
        X.XResizeWindow(_d, dialog, 300, 200);
        Log.Info("repro", "-> disable the owner");
        X.GetPropertyLongs(_d, owner, X.XA_WM_HINTS, X.XA_WM_HINTS);
        X.XChangeProperty(_d, owner, X.XA_WM_HINTS, X.XA_WM_HINTS, 32, X.PropModeReplace,
            new nint[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }, 9);
        SetNormalHints(owner, NormalHints(PMinSize | PMaxSize | PResizeInc | PPosition | PSize, 480, 320, 480, 320));
        SetMotif(owner, new nint[] { 3, 0x24, 0x1a, 0, 0 });
        SetLongs(dialog, "WM_TRANSIENT_FOR", X.XA_WINDOW, owner);
        Map(dialog);
        Pump(_settleMs);

        Log.Info("repro", "-> while the dialog is open: maximize the disabled owner");
        SetMaximized(owner);
        Pump(800);
        SetNormal(owner);
        Pump(800);

        Log.Info("repro", "-> close the dialog: re-enable and activate the owner, destroy counter, destroy window");
        X.XChangeProperty(_d, owner, X.XA_WM_HINTS, X.XA_WM_HINTS, 32, X.PropModeReplace,
            new nint[] { 1, 1, 0, 0, 0, 0, 0, 0, 0 }, 9);
        SetNormalHints(owner, NormalHints(PMinSize | PResizeInc | PPosition | PSize));
        SetMotif(owner, s_motifNormal);
        SetNormalHints(owner, NormalHints(PMinSize | PResizeInc | PPosition | PSize));
        SetMotif(owner, s_motifNormal);
        Activate(owner);
        DestroyLikeAvalonia(dialog);
    }

    private void DestroyLikeAvalonia(nint w)
    {
        if (_windows.TryGetValue(w, out var tw) && tw.Counter != 0)
        {
            X.XSyncDestroyCounter(_d, tw.Counter);
            tw.Counter = 0;
        }
        X.XDestroyWindow(_d, w);
        X.XFlush(_d);
        // Expose events that are already queued must not paint a destroyed window
        _windows.Remove(w);
    }

    private void StepDestroyMapped()
    {
        var w = Create("destroy-mapped", "Destroyed while mapped");
        Map(w);
        Pump(_settleMs);
        DestroyLikeAvalonia(w);
    }

    private void StepMapDestroyRace()
    {
        for (var i = 0; i < 20; i++)
        {
            var w = Create($"race-{i}", $"Race {i}");
            Map(w);
            if (i % 2 == 1)
                Pump(i * 5);
            DestroyLikeAvalonia(w);
        }
    }

    private void StepHideShow()
    {
        var w = Create("hide-show", "Hide and show");
        Map(w);
        Pump(_settleMs);
        for (var i = 0; i < 3; i++)
        {
            Log.Info("repro", "-> hide");
            X.XUnmapWindow(_d, w);
            var ev = new XEvent { type = X.UnmapNotify, send_event = 1, window = _root, subwindow = w };
            X.XSendEvent(_d, _root, 0, (nint)(X.SubstructureRedirectMask | X.SubstructureNotifyMask), ref ev);
            X.XFlush(_d);
            Pump(600);
            Log.Info("repro", "-> show");
            Map(w);
            Pump(600);
        }
    }

    private void StepPopup()
    {
        var owner = Create("popup-owner", "Popup owner");
        Map(owner);
        Pump(_settleMs);
        for (var i = 0; i < 5; i++)
        {
            var p = CreateRaw($"popup-{i}", 300, 200, true);
            SetLongs(p, "_NET_WM_PID", X.XA_CARDINAL, Environment.ProcessId);
            AddSyncProtocol(p, true);
            SetLongs(p, "XdndAware", X.XA_ATOM, 5);
            X.XMoveWindow(_d, p, 200 + i * 20, 200 + i * 20);
            X.XResizeWindow(_d, p, 100, 100);
            Map(p);
            Pump(300);
            X.XUnmapWindow(_d, p);
            DestroyLikeAvalonia(p);
            Pump(100);
        }
    }

    public void Dispose()
    {
        if (_d != 0 && !_closed)
            X.XCloseDisplay(_d);
        _closed = true;
    }
}
