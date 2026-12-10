namespace X11WmProbe;

/// <summary>
/// Process-wide Xlib error handlers. The default Xlib handler exits the process, so both connections need these.
/// </summary>
internal static class XErrors
{
    private static readonly XErrorHandler s_handler = OnError;
    private static readonly XIOErrorHandler s_ioHandler = OnIOError;
    private static readonly Dictionary<nint, string> s_names = new();
    private static readonly Dictionary<nint, int> s_counts = new();
    private static readonly HashSet<nint> s_quiet = new();

    public static void Install()
    {
        X.XSetErrorHandler(s_handler);
        X.XSetIOErrorHandler(s_ioHandler);
    }

    /// <param name="quiet">Only count errors. The monitor races with dying WM windows all the time.</param>
    public static void Register(nint display, string name, bool quiet)
    {
        lock (s_names)
        {
            s_names[display] = name;
            s_counts[display] = 0;
            if (quiet)
                s_quiet.Add(display);
        }
    }

    public static int Count(nint display)
    {
        lock (s_names)
            return s_counts.GetValueOrDefault(display);
    }

    private static int OnError(nint display, ref XErrorEvent e)
    {
        string name;
        bool quiet;
        lock (s_names)
        {
            name = s_names.GetValueOrDefault(display) ?? "x11";
            quiet = s_quiet.Contains(display);
            s_counts[display] = s_counts.GetValueOrDefault(display) + 1;
        }
        if (!quiet)
            Log.Info(name, $"X error {X.ErrorName(e.error_code)} (request {e.request_code}.{e.minor_code}, " +
                           $"resource 0x{e.resourceid:x}, serial {e.serial})");
        return 0;
    }

    private static int OnIOError(nint display)
    {
        string name;
        lock (s_names)
            name = s_names.GetValueOrDefault(display) ?? "x11";
        Log.Alert(name, "connection to the X server is lost. Exiting.");
        Log.Close();
        Environment.Exit(3);
        return 0;
    }
}
