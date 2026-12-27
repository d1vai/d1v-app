using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using D1V.Core.ComputerUse;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static D1V.Platform.ComputerUse.ComputerNative;

namespace D1V.Platform.ComputerUse;

/// <summary>
/// <see cref="IComputerDriver"/> on Windows: windows and processes through user32, the tree through
/// UI Automation (WindowsComputerDriver.Automation.cs), pictures through PrintWindow (one window,
/// also when covered) and input through SendInput. It decides nothing about what is allowed.
/// </summary>
public sealed partial class WindowsComputerDriver : IComputerDriver, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<int, (ComputerAppIdentity App, bool Elevated)> _processes = [];
    private InputWatch? _watch;
    private readonly int _integrity = IntegrityOf(Environment.ProcessId) ?? 0x2000;

    private InputWatch Watch
    {
        get { lock (_gate) return _watch ??= new InputWatch(); }
    }

    /// <summary>Makes Esc call <paramref name="stop"/>; null releases it. False when the hook could not be set.</summary>
    public bool ArmStopKey(Action? stop) => stop is null ? _watch?.Arm(null) ?? true : Watch.Arm(stop);

    /// <summary>Takes the hooks down (computer use was turned off).</summary>
    public void Release()
    {
        lock (_gate)
        {
            _watch?.Dispose();
            _watch = null;
            _processes.Clear();
        }
    }

    public void Dispose() => Release();

    public TimeSpan UserIdle => Watch.UserIdle;

    public bool SecureDesktop
    {
        get
        {
            var desktop = OpenInputDesktop(0, false, 1);
            if (desktop == IntPtr.Zero) return true;
            try
            {
                var name = new StringBuilder(128);
                return !GetUserObjectInformationW(desktop, 2, name, name.Capacity * 2, out _) || name.ToString() != "Default";
            }
            finally { CloseDesktop(desktop); }
        }
    }

    // MARK: Windows

    public IReadOnlyList<ComputerWindow> Windows()
    {
        // Process ids are reused: identities are read again for each listing.
        lock (_gate) _processes.Clear();
        var result = new List<ComputerWindow>();
        EnumWindows((hwnd, _) =>
        {
            if (Listed(hwnd) && Window(hwnd) is { } window) result.Add(window);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static bool Listed(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd) || (GetWindowLongPtrW(hwnd, GWL_EXSTYLE) & (nint)WS_EX_TOOLWINDOW) != 0) return false;
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        return Text(hwnd).Length > 0 && ClassName(hwnd) is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
    }

    private static string Text(IntPtr hwnd)
    {
        var text = new StringBuilder(512);
        GetWindowTextW(hwnd, text, text.Capacity);
        return text.ToString();
    }

    private static string ClassName(IntPtr hwnd)
    {
        var name = new StringBuilder(256);
        GetClassNameW(hwnd, name, name.Capacity);
        return name.ToString();
    }

    public ComputerWindow? Window(long handle) => Window((IntPtr)handle);

    private ComputerWindow? Window(IntPtr hwnd)
    {
        if (GetWindowThreadProcessId(hwnd, out var pid) == 0 || !IsWindowVisible(hwnd)) return null;
        var className = ClassName(hwnd);
        // A packaged app's frame belongs to ApplicationFrameHost; the program is its CoreWindow's.
        if (className == "ApplicationFrameWindow")
        {
            var host = pid;
            EnumChildWindows(hwnd, (child, _) =>
            {
                if (ClassName(child) == "Windows.UI.Core.CoreWindow" && GetWindowThreadProcessId(child, out var other) != 0 && other != host) pid = other;
                return pid == host;
            }, IntPtr.Zero);
        }
        var (app, elevated) = ProcessFacts(pid);
        var dpi = GetDpiForWindow(hwnd);
        return new ComputerWindow(hwnd, pid, Text(hwnd), className, Bounds(hwnd), app)
        {
            IsElevated = elevated,
            IsMinimized = IsIconic(hwnd),
            Scale = dpi == 0 ? 1 : dpi / 96.0,
        };
    }

    private static ComputerRect Bounds(IntPtr hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT rect, Marshal.SizeOf<RECT>()) != 0) GetWindowRect(hwnd, out rect);
        return new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    private (ComputerAppIdentity, bool) ProcessFacts(int pid)
    {
        lock (_gate)
        {
            if (_processes.TryGetValue(pid, out var known)) return known;
        }
        var path = "";
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process != IntPtr.Zero)
        {
            var name = new StringBuilder(1024);
            var size = name.Capacity;
            if (QueryFullProcessImageNameW(process, 0, name, ref size)) path = name.ToString();
            CloseHandle(process);
        }
        var own = pid == Environment.ProcessId || (path.Length > 0 && InstalledApps.IsOwnPath(path));
        var app = path.Length == 0 ? new ComputerAppIdentity("", "Unknown", IsOwn: own) : InstalledApps.Identity(path, own);
        // Unknown counts as elevated: nothing is read or sent there.
        var elevated = IntegrityOf(pid) is not { } level || level > _integrity;
        lock (_gate) _processes[pid] = (app, elevated);
        return (app, elevated);
    }

    private static int? IntegrityOf(int pid)
    {
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero) return null;
        var token = IntPtr.Zero;
        var buffer = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out token)) return null;
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var needed);
            if (needed <= 0) return null;
            buffer = Marshal.AllocHGlobal(needed);
            if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, needed, out _)) return null;
            var sid = Marshal.ReadIntPtr(buffer);
            var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
            return Marshal.ReadInt32(GetSidSubAuthority(sid, count - 1));
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (token != IntPtr.Zero) CloseHandle(token);
            CloseHandle(process);
        }
    }

    public long ForegroundWindow => GetForegroundWindow();

    public long WindowAt(double x, double y) => GetAncestor(WindowFromPoint(new POINT { X = (int)x, Y = (int)y }), GA_ROOT);

    public ComputerInstalledApp? FindInstalled(string name) => InstalledApps.Find(name);

    /// <summary>Without the shell: no arguments, and a program that needs elevation fails instead of prompting.</summary>
    public void Launch(ComputerInstalledApp app)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(app.App.ExePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            });
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw ComputerUseException.Failed($"{app.App.Name} could not be started: {e.Message}");
        }
    }

    // MARK: Pictures

    public async Task<byte[]> CaptureAsync(long window, ComputerImageGeometry geometry, double quality, CancellationToken cancellationToken)
    {
        var (pixels, width, height) = Print((IntPtr)window);
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new InMemoryRandomAccessStream();
        var options = new BitmapPropertySet { { "ImageQuality", new BitmapTypedValue((float)quality, global::Windows.Foundation.PropertyType.Single) } };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, options);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, geometry.ImageWidth);
        encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, geometry.ImageHeight);
        encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        await encoder.FlushAsync();
        stream.Seek(0);
        var bytes = new byte[stream.Size];
        await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        return bytes;
    }

    /// <summary>The window's own drawing, cut to its visible frame.</summary>
    private static (byte[] Pixels, int Width, int Height) Print(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var full)) throw ComputerUseException.Failed("The window cannot be captured.");
        var frame = Bounds(hwnd);
        int fullWidth = full.Right - full.Left, fullHeight = full.Bottom - full.Top;
        int width = (int)frame.Width, height = (int)frame.Height;
        int left = Math.Max(0, (int)frame.X - full.Left), top = Math.Max(0, (int)frame.Y - full.Top);
        width = Math.Min(width, fullWidth - left);
        height = Math.Min(height, fullHeight - top);
        if (width < 1 || height < 1 || (long)fullWidth * fullHeight > 64_000_000)
            throw ComputerUseException.Failed("The window cannot be captured (it may be minimized).");
        var screen = GetDC(IntPtr.Zero);
        var dc = CreateCompatibleDC(screen);
        var header = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = fullWidth, biHeight = -fullHeight, biPlanes = 1, biBitCount = 32 };
        var bitmap = CreateDIBSection(dc, ref header, 0, out var bits, IntPtr.Zero, 0);
        try
        {
            if (bitmap == IntPtr.Zero) throw ComputerUseException.Failed("The window cannot be captured.");
            var previous = SelectObject(dc, bitmap);
            var printed = PrintWindow(hwnd, dc, PW_RENDERFULLCONTENT);
            SelectObject(dc, previous);
            if (!printed) throw ComputerUseException.Failed("The window cannot be captured.");
            var pixels = new byte[width * height * 4];
            for (var row = 0; row < height; row++)
                Marshal.Copy(bits + ((row + top) * fullWidth + left) * 4, pixels, row * width * 4, width * 4);
            return (pixels, width, height);
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            DeleteDC(dc);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // MARK: Input

    public bool Activate(long window)
    {
        var hwnd = (IntPtr)window;
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        if (SetForegroundWindow(hwnd) && GetForegroundWindow() == hwnd) return true;
        // Windows lets the process that sent the last input set the foreground window. An empty mouse
        // event counts; a tap of Alt would put the keyboard in the app's menu bar.
        Send([Mouse(0)]);
        SetForegroundWindow(hwnd);
        return GetForegroundWindow() == hwnd;
    }

    private static INPUT Key(ushort virtualKey, bool up)
    {
        var extended = virtualKey is >= 0x21 and <= 0x2E;
        return new()
        {
            Type = INPUT_KEYBOARD,
            Data = new()
            {
                Keyboard = new()
                {
                    wVk = virtualKey,
                    dwFlags = (up ? KEYEVENTF_KEYUP : 0) | (extended ? KEYEVENTF_EXTENDEDKEY : 0),
                    dwExtraInfo = InputWatch.Marker,
                },
            },
        };
    }

    private static INPUT Unicode(char unit, bool up) => new()
    {
        Type = INPUT_KEYBOARD,
        Data = new() { Keyboard = new() { wScan = unit, dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0), dwExtraInfo = InputWatch.Marker } },
    };

    private static INPUT Mouse(uint flags, int x = 0, int y = 0, int data = 0) => new()
    {
        Type = INPUT_MOUSE,
        Data = new() { Mouse = new() { dx = x, dy = y, mouseData = data, dwFlags = flags, dwExtraInfo = InputWatch.Marker } },
    };

    private static INPUT MoveTo(double x, double y)
    {
        int left = GetSystemMetrics(SM_XVIRTUALSCREEN), top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN)), height = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        return Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
            (int)Math.Round((x - left) * 65535 / (width - 1)), (int)Math.Round((y - top) * 65535 / (height - 1)));
    }

    private static void Send(INPUT[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) != inputs.Length)
            throw ComputerUseException.Failed("Windows did not accept the input.");
    }

    public void Click(double x, double y, int count)
    {
        var inputs = new List<INPUT> { MoveTo(x, y) };
        for (var i = 0; i < count; i++) inputs.AddRange([Mouse(MOUSEEVENTF_LEFTDOWN), Mouse(MOUSEEVENTF_LEFTUP)]);
        Send([.. inputs]);
    }

    public void Wheel(double x, double y, ComputerDirection direction, int lines)
    {
        // One notch of the wheel scrolls three lines by default.
        var delta = 120 * Math.Max(1, (lines + 2) / 3);
        var (flags, data) = direction switch
        {
            ComputerDirection.Up => (MOUSEEVENTF_WHEEL, delta),
            ComputerDirection.Down => (MOUSEEVENTF_WHEEL, -delta),
            ComputerDirection.Left => (MOUSEEVENTF_HWHEEL, -delta),
            _ => (MOUSEEVENTF_HWHEEL, delta),
        };
        Send([MoveTo(x, y), Mouse(flags, data: data)]);
    }

    public void SendKey(ComputerKeyChord chord)
    {
        var held = new List<ushort>();
        if (chord.Modifiers.HasFlag(ComputerModifiers.Control)) held.Add(0x11);
        if (chord.Modifiers.HasFlag(ComputerModifiers.Alt)) held.Add(0x12);
        if (chord.Modifiers.HasFlag(ComputerModifiers.Shift)) held.Add(0x10);
        var inputs = held.Select(k => Key(k, false)).ToList();
        inputs.Add(Key(chord.VirtualKey, false));
        inputs.Add(Key(chord.VirtualKey, true));
        inputs.AddRange(held.AsEnumerable().Reverse().Select(k => Key(k, true)));
        Send([.. inputs]);
    }

    public void SendText(string text)
    {
        if (text.Length > 0) Send([.. text.SelectMany(c => new[] { Unicode(c, false), Unicode(c, true) })]);
    }
}
