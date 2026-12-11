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
        child.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
                Log.Info("avalonia", e.Data);
        };
        child.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
                Log.Info("avalonia", "stderr: " + e.Data);
        };
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();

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

        Thread.Sleep(1000);
        if (monitor.Generation != generation || monitor.StormCount != storms || monitor.InStorm)
        {
            Log.Alert("avalonia", $"the window manager changed, crashed or caused a storm while the Avalonia app " +
                                  $"ran. WM now: {monitor.Current}");
            ok = false;
        }
        return ok;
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
        if (_plain)
            return;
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
    }
}
