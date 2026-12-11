using System.Runtime.InteropServices;
using System.Text;

namespace X11WmProbe;

/// <summary>
/// XEvent union. Offsets match the LP64 Xlib layout; the overlapping fields belong to different event types.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 192)]
internal struct XEvent
{
    [FieldOffset(0)] public int type;
    [FieldOffset(8)] public nuint serial;
    [FieldOffset(16)] public int send_event;
    [FieldOffset(24)] public nint display;

    // XAnyEvent.window, XPropertyEvent.window, XClientMessageEvent.window, XExposeEvent.window,
    // and the "event" field of the structure events.
    [FieldOffset(32)] public nint window;

    // Structure events (Create/Destroy/Map/Unmap/Reparent/Configure): the window the event is about.
    [FieldOffset(40)] public nint subwindow;

    [FieldOffset(40)] public nint property_atom;
    [FieldOffset(48)] public nint property_time;
    [FieldOffset(56)] public int property_state;

    [FieldOffset(40)] public nint message_type;
    [FieldOffset(48)] public int format;
    [FieldOffset(56)] public nint l0;
    [FieldOffset(64)] public nint l1;
    [FieldOffset(72)] public nint l2;
    [FieldOffset(80)] public nint l3;
    [FieldOffset(88)] public nint l4;

    [FieldOffset(48)] public int configure_x;
    [FieldOffset(52)] public int configure_y;
    [FieldOffset(56)] public int configure_width;
    [FieldOffset(60)] public int configure_height;

    [FieldOffset(48)] public nint reparent_parent;

    [FieldOffset(48)] public int unmap_from_configure;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XErrorEvent
{
    public int type;
    public nint display;
    public nuint resourceid;
    public nuint serial;
    public byte error_code;
    public byte request_code;
    public byte minor_code;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XVisualInfo
{
    public nint visual;
    public nuint visualid;
    public int screen;
    public int depth;
    public int c_class;
    public nuint red_mask;
    public nuint green_mask;
    public nuint blue_mask;
    public int colormap_size;
    public int bits_per_rgb;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XSetWindowAttributes
{
    public nint background_pixmap;
    public nuint background_pixel;
    public nint border_pixmap;
    public nuint border_pixel;
    public int bit_gravity;
    public int win_gravity;
    public int backing_store;
    public nuint backing_planes;
    public nuint backing_pixel;
    public int save_under;
    public nint event_mask;
    public nint do_not_propagate_mask;
    public int override_redirect;
    public nint colormap;
    public nint cursor;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XSyncValue
{
    public int hi;
    public uint lo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XResClientIdSpec
{
    public nint client;
    public uint mask;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PollFd
{
    public int fd;
    public short events;
    public short revents;
}

internal delegate int XErrorHandler(nint display, ref XErrorEvent error);
internal delegate int XIOErrorHandler(nint display);

internal static unsafe class X
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXext = "libXext.so.6";
    private const string LibXRes = "libXRes.so.1";

    public const int KeyPress = 2, Expose = 12, CreateNotify = 16, DestroyNotify = 17, UnmapNotify = 18,
        MapNotify = 19, ReparentNotify = 21, ConfigureNotify = 22, PropertyNotify = 28, ClientMessage = 33;

    public const long KeyPressMask = 1L << 0, KeyReleaseMask = 1L << 1, KeymapStateMask = 1L << 14,
        ExposureMask = 1L << 15, VisibilityChangeMask = 1L << 16, StructureNotifyMask = 1L << 17,
        SubstructureNotifyMask = 1L << 19, SubstructureRedirectMask = 1L << 20, FocusChangeMask = 1L << 21,
        PropertyChangeMask = 1L << 22, ColormapChangeMask = 1L << 23;

    public const uint CWBackPixmap = 1 << 0, CWBackPixel = 1 << 1, CWBorderPixel = 1 << 3, CWBitGravity = 1 << 4,
        CWWinGravity = 1 << 5, CWBackingStore = 1 << 6, CWOverrideRedirect = 1 << 9, CWEventMask = 1 << 11,
        CWColormap = 1 << 13;

    public const int PropModeReplace = 0;
    public const int XA_ATOM = 4, XA_CARDINAL = 6, XA_STRING = 31, XA_WINDOW = 33, XA_WM_HINTS = 35,
        XA_WM_NORMAL_HINTS = 40, XA_WM_SIZE_HINTS = 41, XA_WM_TRANSIENT_FOR = 68;

    [DllImport(LibX11)] public static extern int XInitThreads();
    [DllImport(LibX11)] public static extern nint XOpenDisplay(string? name);
    [DllImport(LibX11)] public static extern int XCloseDisplay(nint display);
    [DllImport(LibX11)] public static extern int XDefaultScreen(nint display);
    [DllImport(LibX11)] public static extern nint XRootWindow(nint display, int screen);
    [DllImport(LibX11)] public static extern int XConnectionNumber(nint display);
    [DllImport(LibX11)] public static extern nint XServerVendor(nint display);
    [DllImport(LibX11)] public static extern int XVendorRelease(nint display);
    [DllImport(LibX11)] public static extern nint XInternAtom(nint display, string name, int onlyIfExists);
    [DllImport(LibX11)] public static extern nint XGetAtomName(nint display, nint atom);
    [DllImport(LibX11)] public static extern int XFree(nint data);
    [DllImport(LibX11)] public static extern int XSelectInput(nint display, nint window, nint mask);
    [DllImport(LibX11)] public static extern int XPending(nint display);
    [DllImport(LibX11)] public static extern int XNextEvent(nint display, out XEvent ev);
    [DllImport(LibX11)] public static extern int XFlush(nint display);
    [DllImport(LibX11)] public static extern int XSync(nint display, int discard);
    [DllImport(LibX11)] public static extern nint XGetSelectionOwner(nint display, nint selection);
    [DllImport(LibX11)] public static extern nint XSetErrorHandler(XErrorHandler handler);
    [DllImport(LibX11)] public static extern nint XSetIOErrorHandler(XIOErrorHandler handler);

    [DllImport(LibX11)]
    public static extern int XGetWindowProperty(nint display, nint window, nint property, nint offset, nint length,
        int delete, nint reqType, out nint actualType, out int actualFormat, out nuint nitems, out nuint bytesAfter,
        out nint prop);

    [DllImport(LibX11)]
    public static extern int XChangeProperty(nint display, nint window, nint property, nint type, int format,
        int mode, nint[] data, int nelements);

    [DllImport(LibX11)]
    public static extern int XChangeProperty(nint display, nint window, nint property, nint type, int format,
        int mode, byte[] data, int nelements);

    [DllImport(LibX11)] public static extern int XDeleteProperty(nint display, nint window, nint property);

    [DllImport(LibX11)]
    public static extern nint XCreateWindow(nint display, nint parent, int x, int y, uint width, uint height,
        uint borderWidth, int depth, uint windowClass, nint visual, nuint valueMask, ref XSetWindowAttributes attrs);

    [DllImport(LibX11)]
    public static extern nint XCreateSimpleWindow(nint display, nint parent, int x, int y, uint width, uint height,
        uint borderWidth, nuint border, nuint background);

    [DllImport(LibX11)] public static extern int XMapWindow(nint display, nint window);
    [DllImport(LibX11)] public static extern int XUnmapWindow(nint display, nint window);
    [DllImport(LibX11)] public static extern int XDestroyWindow(nint display, nint window);
    [DllImport(LibX11)] public static extern int XMoveWindow(nint display, nint window, int x, int y);
    [DllImport(LibX11)] public static extern int XResizeWindow(nint display, nint window, uint width, uint height);

    [DllImport(LibX11)]
    public static extern int XSendEvent(nint display, nint window, int propagate, nint mask, ref XEvent ev);

    [DllImport(LibX11)]
    public static extern int XMatchVisualInfo(nint display, int screen, int depth, int visualClass, out XVisualInfo info);

    [DllImport(LibX11)] public static extern nint XCreateColormap(nint display, nint window, nint visual, int alloc);
    [DllImport(LibX11)] public static extern nint XCreateGC(nint display, nint drawable, nuint mask, nint values);
    [DllImport(LibX11)] public static extern int XFreeGC(nint display, nint gc);
    [DllImport(LibX11)] public static extern int XSetForeground(nint display, nint gc, nuint color);

    [DllImport(LibX11)]
    public static extern int XFillRectangle(nint display, nint drawable, nint gc, int x, int y, uint w, uint h);

    [DllImport(LibXext)] public static extern int XSyncQueryExtension(nint display, out int eventBase, out int errorBase);
    [DllImport(LibXext)] public static extern int XSyncInitialize(nint display, out int major, out int minor);
    [DllImport(LibXext)] public static extern nint XSyncCreateCounter(nint display, XSyncValue initial);
    [DllImport(LibXext)] public static extern int XSyncSetCounter(nint display, nint counter, XSyncValue value);
    [DllImport(LibXext)] public static extern int XSyncDestroyCounter(nint display, nint counter);

    [DllImport(LibXRes)]
    private static extern int XResQueryClientIds(nint display, nint numSpecs, XResClientIdSpec* specs,
        out nint numIds, out nint ids);

    [DllImport(LibXRes)] private static extern int XResGetClientPid(nint value);
    [DllImport(LibXRes)] private static extern void XResClientIdsDestroy(nint numIds, nint ids);

    [DllImport("libc", SetLastError = true)] public static extern int poll(PollFd* fds, nuint nfds, int timeout);

    private static bool s_xresMissing;

    /// <summary>
    /// Finds the PID of the client that owns <paramref name="window"/> through the X-Resource extension.
    /// </summary>
    public static int? GetClientPid(nint display, nint window)
    {
        if (s_xresMissing || window == 0)
            return null;
        try
        {
            var spec = new XResClientIdSpec { client = window, mask = 2 /* XRES_CLIENT_ID_PID_MASK */ };
            if (XResQueryClientIds(display, 1, &spec, out var count, out var ids) != 0 || ids == 0)
                return null;
            try
            {
                // sizeof(XResClientIdValue) == 32 on LP64: spec (16), length (8), value (8)
                for (var i = 0; i < count; i++)
                {
                    var pid = XResGetClientPid(ids + i * 32);
                    if (pid > 0)
                        return pid;
                }
                return null;
            }
            finally
            {
                XResClientIdsDestroy(count, ids);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            s_xresMissing = true;
            Log.Warn("x11", "libXRes is not available, WM process detection uses _NET_WM_PID only");
            return null;
        }
    }

    public static nint[]? GetPropertyLongs(nint display, nint window, nint property, nint type)
    {
        if (XGetWindowProperty(display, window, property, 0, 0x7fffffff, 0, type, out var actualType,
                out var format, out var nitems, out _, out var prop) != 0)
            return null;
        try
        {
            if (prop == 0 || format != 32 || actualType == 0)
                return null;
            var result = new nint[(int)nitems];
            new ReadOnlySpan<nint>((void*)prop, result.Length).CopyTo(result);
            return result;
        }
        finally
        {
            if (prop != 0)
                XFree(prop);
        }
    }

    public static string? GetPropertyUtf8(nint display, nint window, nint property, nint type)
    {
        if (XGetWindowProperty(display, window, property, 0, 0x7fffffff, 0, type, out _, out var format,
                out var nitems, out _, out var prop) != 0)
            return null;
        try
        {
            if (prop == 0 || format != 8)
                return null;
            return Encoding.UTF8.GetString((byte*)prop, (int)nitems);
        }
        finally
        {
            if (prop != 0)
                XFree(prop);
        }
    }

    [DllImport(LibX11)] public static extern nint XListProperties(nint display, nint window, out int count);

    /// <summary>A GetProperty request with the given type and length (in 32-bit units); the data is dropped.</summary>
    public static void ReadPropertyRaw(nint display, nint window, nint property, nint type, nint length)
    {
        if (XGetWindowProperty(display, window, property, 0, length, 0, type, out _, out _, out _, out _,
                out var prop) == 0 && prop != 0)
            XFree(prop);
    }

    public static void ListProperties(nint display, nint window)
    {
        var list = XListProperties(display, window, out _);
        if (list != 0)
            XFree(list);
    }

    /// <summary>Reads a property of any type and drops the data. Returns false if it does not exist.</summary>
    public static bool ReadProperty(nint display, nint window, nint property)
    {
        if (XGetWindowProperty(display, window, property, 0, 0x7fffffff, 0, 0, out var type, out _, out _, out _,
                out var prop) != 0)
            return false;
        if (prop != 0)
            XFree(prop);
        return type != 0;
    }

    public static string? PtrToString(nint ptr) => ptr == 0 ? null : Marshal.PtrToStringUTF8(ptr);

    public static bool WaitReadable(int fd, int timeoutMs)
    {
        var p = new PollFd { fd = fd, events = 1 /* POLLIN */ };
        return poll(&p, 1, timeoutMs) > 0;
    }

    public static string ErrorName(byte code) => code switch
    {
        1 => "BadRequest", 2 => "BadValue", 3 => "BadWindow", 4 => "BadPixmap", 5 => "BadAtom",
        6 => "BadCursor", 7 => "BadFont", 8 => "BadMatch", 9 => "BadDrawable", 10 => "BadAccess",
        11 => "BadAlloc", 12 => "BadColor", 13 => "BadGC", 14 => "BadIDChoice", 15 => "BadName",
        16 => "BadLength", 17 => "BadImplementation", _ => "error " + code
    };
}
