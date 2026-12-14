using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace X11WmProbe;

/// <summary>
/// Runs the Avalonia hello world in a child process, so a hang or crash there does not stop the monitors.
/// </summary>
internal static class AvaloniaStage
{
    public const string ChildArg = "--avalonia-child";
    public const string PlainArg = "--avalonia-plain";
    private const string IdleBeginMarker = "@@idle-begin";
    internal const int IdleMs = 8000;
    private const int QuietMs = 2000;
    private const int KickReads = 20;
    private const int AfterKickMs = 4000;

    /// <summary>The fix check result for the summary, or null if the check did not run.</summary>
    public static string? Verdict { get; private set; }
    public static bool VerdictIsProblem { get; private set; }
    public static bool FixConfirmed { get; private set; }

    public static bool Run(WmMonitor monitor, bool plain, int timeoutSeconds)
    {
        Log.Section(plain ? "Avalonia hello world" : "Avalonia hello world with a window state tour");
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        var self = Environment.ProcessPath!;
        if (Path.GetFileNameWithoutExtension(self) == "dotnet")
            psi.ArgumentList.Add(typeof(AvaloniaStage).Assembly.Location);
        psi.FileName = self;
        psi.ArgumentList.Add(ChildArg);
        if (plain)
            psi.ArgumentList.Add(PlainArg);

        var generation = monitor.Generation;
        var storms = monitor.StormCount;
        var checkEvents = monitor.CheckEventsTotal;
        var clock = Stopwatch.StartNew();
        using var child = Process.Start(psi)!;
        Log.Info("avalonia", $"started the child process, PID {child.Id}");
        var idleBegin = new ManualResetEventSlim();
        string? avaloniaVersion = null;
        long? maxStall = null;
        child.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null)
                return;
            Log.Info("avalonia", e.Data);
            if (e.Data == IdleBeginMarker)
                idleBegin.Set();
            else if (e.Data.StartsWith("Avalonia "))
                avaloniaVersion = e.Data.Substring("Avalonia ".Length);
            else if (e.Data.StartsWith("window closed. Longest gap between UI timer ticks: ")
                     && long.TryParse(e.Data.Split(' ')[8], out var stall))
                maxStall = stall;
        };
        child.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
                Log.Info("avalonia", "stderr: " + e.Data);
        };
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        FixCheck? fixCheck = null;
        var fixCheckThread = new Thread(() =>
        {
            if (!plain)
                fixCheck = RunFixCheck(monitor, idleBegin, child);
        }) { IsBackground = true };
        fixCheckThread.Start();

        var ok = true;
        // A feedback loop also loads the X server for everyone else on it, so do not let it run long
        const int loopSecondsLimit = 10;
        var loopSeconds = 0;
        var lastEvents = monitor.CheckEventsTotal;
        while (!child.WaitForExit(1000))
        {
            var events = monitor.CheckEventsTotal;
            loopSeconds = events - lastEvents > 1000 ? loopSeconds + 1 : 0;
            lastEvents = events;
            if (loopSeconds >= loopSecondsLimit)
            {
                Log.Alert("avalonia", $"_NET_SUPPORTING_WM_CHECK notifications ran above 1000/s for {loopSecondsLimit} s " +
                                      "(feedback loop). Killing the app to protect the X server.");
                child.Kill(true);
                ok = false;
                break;
            }
            if (clock.Elapsed.TotalSeconds >= timeoutSeconds)
            {
                Log.Alert("avalonia", $"the Avalonia app did not finish in {timeoutSeconds} s. It is stuck. Killing it.");
                child.Kill(true);
                ok = false;
                break;
            }
        }
        child.WaitForExit();
        if (ok && child.ExitCode != 0)
        {
            Log.Alert("avalonia", $"the Avalonia app exited with code {child.ExitCode}");
            ok = false;
        }
        else if (ok)
            Log.Ok("avalonia", "the Avalonia app finished normally");

        var rewrites = monitor.CheckEventsTotal - checkEvents;
        var rate = rewrites / clock.Elapsed.TotalSeconds;
        var rewriteMessage = $"the server sent {rewrites} _NET_SUPPORTING_WM_CHECK notifications while the Avalonia " +
                             $"app ran ({rate:0.0}/s)";
        if (rate > 100)
        {
            Log.Alert("avalonia", rewriteMessage + ". The app and the server are in a feedback loop.");
            ok = false;
        }
        else
            Log.Info("avalonia", rewriteMessage);

        fixCheckThread.Join(TimeSpan.FromSeconds(10));
        ReportVerdict(fixCheck, ok, avaloniaVersion, rate, maxStall);

        Thread.Sleep(1000);
        if (monitor.Generation != generation || monitor.StormCount != storms || monitor.InStorm)
        {
            Log.Alert("avalonia", $"the window manager changed, crashed or caused a storm while the Avalonia app " +
                                  $"ran. WM now: {monitor.Current}");
            ok = false;
        }
        return ok;
    }

    private sealed record FixCheck(long Quiet, long AfterKick, bool Interrupted);

    /// <summary>
    /// Measures the notifications while the app is idle, then reads the root _NET_SUPPORTING_WM_CHECK
    /// from another connection. A server like Exceed TurboX sends one notification for each read.
    /// An app with the feedback loop multiplies them.
    /// </summary>
    private static FixCheck? RunFixCheck(WmMonitor monitor, ManualResetEventSlim idleBegin, Process child)
    {
        while (!idleBegin.Wait(500))
            if (child.HasExited)
                return null;
        var start = monitor.CheckEventsTotal;
        if (child.WaitForExit(QuietMs))
            return new FixCheck(monitor.CheckEventsTotal - start, 0, true);
        var quiet = monitor.CheckEventsTotal - start;

        var display = X.XOpenDisplay(null);
        if (display == 0)
        {
            Log.Warn("avalonia", "fix check: cannot open the X display for the reads");
            return null;
        }
        var beforeKick = monitor.CheckEventsTotal;
        try
        {
            var root = X.XRootWindow(display, X.XDefaultScreen(display));
            var check = X.XInternAtom(display, "_NET_SUPPORTING_WM_CHECK", 0);
            var window = X.XInternAtom(display, "WINDOW", 0);
            Log.Info("avalonia", $"fix check: {quiet} notifications in {QuietMs} ms of idle time. " +
                                 $"Now the probe reads the root _NET_SUPPORTING_WM_CHECK {KickReads} times.");
            monitor.ExpectRewrites = true;
            for (var c = 0; c < KickReads; c++)
            {
                X.ReadPropertyRaw(display, root, check, window, 1);
                X.XSync(display, 0);
            }
        }
        finally
        {
            X.XCloseDisplay(display);
        }
        // The monitor checks the rate once per second
        var interrupted = child.WaitForExit(1500);
        monitor.ExpectRewrites = false;
        interrupted = interrupted || child.WaitForExit(AfterKickMs - 1500);
        return new FixCheck(quiet, monitor.CheckEventsTotal - beforeKick, interrupted);
    }

    private static void ReportVerdict(FixCheck? check, bool appOk, string? version, double rate, long? maxStall)
    {
        var app = $"Avalonia {version ?? "(unknown version)"}";
        var stall = maxStall is { } ms ? $", longest UI stall {ms} ms" : "";
        if (check == null || check.Interrupted)
        {
            Verdict = appOk
                ? $"{app}: the fix check did not complete, because the app stopped before the end of its idle phase"
                : $"{app}: FEEDBACK LOOP PRESENT or the app is stuck. The probe killed the app before the " +
                  $"fix check completed ({rate:0.0}/s for the full run{stall})";
            VerdictIsProblem = true;
            Log.Alert("avalonia", Verdict);
            return;
        }

        var details = $"{check.Quiet} notifications in {QuietMs / 1000} s of idle time, {check.AfterKick} in " +
                      $"{AfterKickMs / 1000} s after {KickReads} outside reads, {rate:0.0}/s for the full run{stall}";
        var loop = !appOk || check.Quiet > QuietMs / 1000 * 2 || check.AfterKick > KickReads * 2 + 10 || rate > 20
                   || maxStall > 600;
        if (loop)
            Verdict = $"{app}: FEEDBACK LOOP PRESENT. The app reacts to _NET_SUPPORTING_WM_CHECK notifications " +
                      $"with more reads ({details})";
        else if (check.AfterKick < KickReads / 2)
            Verdict = $"{app}: no loop, but this X server does not send a notification for each read " +
                      $"({details}). This environment cannot confirm the fix.";
        else
            Verdict = $"{app}: FIX CONFIRMED. The server sends a notification for each read, " +
                      $"and the app does not react to them ({details})";
        VerdictIsProblem = loop;
        FixConfirmed = !loop && check.AfterKick >= KickReads / 2;
        if (loop)
            Log.Alert("avalonia", Verdict);
        else
            Log.Ok("avalonia", Verdict);
    }

    public static int RunChild(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Say("unhandled exception: " + e.ExceptionObject);
        ProbeApp.Plain = args.Contains(PlainArg);
        Say($"Avalonia {typeof(AppBuilder).Assembly.GetName().Version}");
        return AppBuilder.Configure<ProbeApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose);
    }

    /// <summary>Prints the window manager state that Avalonia detected. It uses private API, so it uses reflection.</summary>
    public static void ReportWmState(string when)
    {
        try
        {
            var locator = typeof(AppBuilder).Assembly.GetType("Avalonia.AvaloniaLocator")
                          ?? Type.GetType("Avalonia.AvaloniaLocator, Avalonia.Base");
            var resolver = locator!.GetProperty("Current")!.GetValue(null)!;
            var platformType = Type.GetType("Avalonia.Platform.IWindowingPlatform, Avalonia.Controls")!;
            var platform = resolver.GetType().GetMethod("GetService", [typeof(Type)])!.Invoke(resolver, [platformType]);
            var globals = platform?.GetType().GetProperty("Globals")?.GetValue(platform);
            if (globals == null)
            {
                Say($"WM state {when}: not available (platform {platform?.GetType().Name ?? "none"})");
                return;
            }
            var t = globals.GetType();
            var name = t.GetProperty("WmName")?.GetValue(globals);
            var mode = t.GetProperty("ActivationTrackingMode")?.GetValue(globals);
            var supported = t.GetProperty("NetSupported")?.GetValue(globals) as Array;
            Say($"WM state {when}: name \"{name ?? "(none)"}\", activation tracking {mode}, " +
                $"_NET_SUPPORTED atoms: {supported?.Length.ToString() ?? "none"}");
        }
        catch (Exception e)
        {
            Say($"WM state {when}: cannot read it ({e.GetType().Name}: {e.Message})");
        }
    }

    public static void Say(string message)
    {
        Console.Out.WriteLine(message);
        Console.Out.Flush();
    }
}

internal sealed class ProbeApp : Application
{
    public static bool Plain;

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new ProbeWindow(Plain);
        base.OnFrameworkInitializationCompleted();
    }
}

internal sealed class ProbeWindow : Window
{
    private readonly bool _plain;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastTick;
    private long _maxStall;
    private bool _started;
    private readonly DispatcherTimer _stallTimer;

    public ProbeWindow(bool plain)
    {
        _plain = plain;
        Title = "x11-wm-probe: Avalonia hello world";
        Width = 480;
        Height = 240;
        Content = new TextBlock
        {
            Text = "Hello, World!",
            FontSize = 32,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.SteelBlue
        };

        // Detects a stuck UI thread, for example one that drains an endless X event storm
        _stallTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Input, (_, _) =>
        {
            var now = _clock.ElapsedMilliseconds;
            var gap = now - _lastTick;
            _lastTick = now;
            if (gap > 600)
                AvaloniaStage.Say($"WARNING: the UI thread was blocked for {gap} ms");
            _maxStall = Math.Max(_maxStall, gap);
        });

        Opened += async (_, _) =>
        {
            AvaloniaStage.Say("window opened");
            // Show() after Hide() raises Opened again
            if (_started)
                return;
            _started = true;
            _lastTick = _clock.ElapsedMilliseconds;
            _stallTimer.Start();
            try
            {
                await RunScenario();
            }
            catch (Exception e)
            {
                AvaloniaStage.Say("scenario failed: " + e);
            }
            AvaloniaStage.Say("closing the window");
            Close();
        };
        Activated += (_, _) => AvaloniaStage.Say("window activated");
        Deactivated += (_, _) => AvaloniaStage.Say("window deactivated");
        Closed += (_, _) =>
        {
            _stallTimer.Stop();
            AvaloniaStage.Say($"window closed. Longest gap between UI timer ticks: {_maxStall} ms (100 ms expected)");
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
                AvaloniaStage.Say($"window state: {e.NewValue}");
        };
    }

    private async Task Step(string name, Action action)
    {
        AvaloniaStage.Say("-> " + name);
        action();
        await Task.Delay(1000);
    }

    private async Task RunScenario()
    {
        await Task.Delay(1500);
        AvaloniaStage.ReportWmState("after start");
        if (_plain)
            return;
        AvaloniaStage.Say("@@idle-begin");
        await Task.Delay(AvaloniaStage.IdleMs);
        AvaloniaStage.Say("idle phase ended");
        await Step("maximize", () => WindowState = WindowState.Maximized);
        await Step("normal", () => WindowState = WindowState.Normal);
        await Step("fullscreen", () => WindowState = WindowState.FullScreen);
        await Step("normal", () => WindowState = WindowState.Normal);
        await Step("minimize", () => WindowState = WindowState.Minimized);
        await Step("restore", () => WindowState = WindowState.Normal);
        await Step("topmost on", () => Topmost = true);
        await Step("topmost off", () => Topmost = false);
        Window? dialog = null;
        await Step("show a modal dialog", () =>
        {
            dialog = new Window
            {
                Title = "x11-wm-probe: dialog",
                Width = 300,
                Height = 150,
                Content = new TextBlock { Text = "Modal dialog", Margin = new Thickness(20) }
            };
            _ = dialog.ShowDialog(this);
        });
        await Step("close the dialog", () => dialog!.Close());
        await Step("hide", Hide);
        await Step("show", Show);
        AvaloniaStage.ReportWmState("after the tour");
    }
}
