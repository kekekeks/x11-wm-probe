namespace X11WmProbe;

internal static class Log
{
    private static readonly object s_lock = new();
    private static StreamWriter? s_file;

    public static string? FilePath { get; private set; }
    public static int AlertCount { get; private set; }

    public static void Init(string path)
    {
        FilePath = Path.GetFullPath(path);
        s_file = new StreamWriter(new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true
        };
    }

    public static void Info(string category, string message) => Write(category, message, null);
    public static void Warn(string category, string message) => Write(category, "WARNING: " + message, ConsoleColor.Yellow);
    public static void Ok(string category, string message) => Write(category, message, ConsoleColor.Green);

    public static void Alert(string category, string message)
    {
        lock (s_lock)
            AlertCount++;
        Write(category, "ALERT: " + message, ConsoleColor.Red);
    }

    public static void Section(string title)
    {
        Write("probe", "", null);
        Write("probe", "======== " + title + " ========", ConsoleColor.Cyan);
    }

    private static void Write(string category, string message, ConsoleColor? color)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{category,-9}] {message}";
        lock (s_lock)
        {
            if (color is { } c)
            {
                var old = Console.ForegroundColor;
                Console.ForegroundColor = c;
                Console.WriteLine(line);
                Console.ForegroundColor = old;
            }
            else
                Console.WriteLine(line);
            s_file?.WriteLine(line);
        }
    }

    public static void Close()
    {
        lock (s_lock)
        {
            s_file?.Dispose();
            s_file = null;
        }
    }
}
