using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using D1V.Core.Localization;
using D1V.Core.Voice;
using Interop.UIAutomationClient;
using Windows.ApplicationModel.DataTransfer;
using static D1V.Platform.Voice.VoiceNative;

namespace D1V.Platform.Voice;

/// <summary>
/// Runs the steps of a voice command on the window in front: the user is at the PC and talking
/// about what is in front of them, so keys go there as if typed. Everything is local.
/// UI Automation is called off the UI thread, which D1V's own window needs to answer it.
/// </summary>
public sealed class WindowsVoiceExecutor : IVoiceExecutor
{
    private const int Edit = 50004, Document = 50030;
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(450);
    private const int MaxElements = 6000;

    private static readonly HashSet<string> Terminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "cmd", "powershell", "pwsh", "conhost", "wezterm-gui", "alacritty", "mintty", "Tabby", "Hyper",
    };

    private CUIAutomation8? _client;
    /// <summary>Only touched on thread pool (MTA) threads, so it is never tied to the UI thread.</summary>
    private CUIAutomation8 Automation => _client ??= new CUIAutomation8();

    // MARK: What is in front

    public async Task<VoiceFront> FrontAsync()
    {
        var window = GetForegroundWindow();
        GetWindowThreadProcessId(window, out var pid);
        var title = new StringBuilder(512);
        GetWindowTextW(window, title, title.Capacity);
        var kind = new StringBuilder(256);
        GetClassNameW(window, kind, kind.Capacity);
        var process = "";
        try { using var p = Process.GetProcessById((int)pid); process = p.ProcessName; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { }
        var front = new VoiceFront
        {
            App = process,
            Window = title.ToString(),
            IsSelf = pid == Environment.ProcessId,
            IsTerminal = Terminals.Contains(process) || kind.ToString() is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS",
        };
        var read = Task.Run(() =>
        {
            var element = Automation.GetFocusedElement();
            var type = element.CurrentControlType;
            var name = element.CurrentName ?? "";
            return front with
            {
                // An editor's built-in terminal (VS Code names it "Terminal 1, …").
                IsTerminal = front.IsTerminal || name.StartsWith("Terminal", StringComparison.Ordinal) || name.StartsWith("终端", StringComparison.Ordinal),
                Focused = name,
                FocusIsText = type is Edit or Document,
                FocusIsPassword = element.CurrentIsPassword != 0,
            };
        });
        try
        {
            if (await Task.WhenAny(read, Task.Delay(Budget)) == read) return await read;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidOperationException) { }
        return front with { FocusUnknown = true };
    }

    /// <summary>A lower process cannot send keys to an elevated window; Windows drops them without a word.</summary>
    private static bool IsOutOfReach(IntPtr window)
    {
        if (Environment.IsPrivilegedProcess) return false;
        GetWindowThreadProcessId(window, out var pid);
        var process = OpenProcess(0x1000, false, pid);
        if (process == IntPtr.Zero) return true;
        try
        {
            if (!OpenProcessToken(process, 0x0008, out var token)) return true;
            try { return GetTokenInformation(token, 20, out var elevated, sizeof(int), out _) && elevated != 0; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    private static void RequireReach()
    {
        if (IsOutOfReach(GetForegroundWindow())) throw Blocked();
    }

    private static VoiceFailure Blocked() => new(L.T("Windows blocked input to that window (it may run as administrator)"));

    // MARK: Steps

    public async Task<string> RunAsync(VoiceStep step)
    {
        switch (step)
        {
            case VoiceStep.OpenApp open:
                Open(open.App);
                return L.T("Opened {0}", open.App.Name);
            case VoiceStep.QuitApp quit:
            {
                var running = Running(quit.App);
                if (running.Count == 0) return L.T("{0} is not running", quit.App.Name);
                foreach (var process in running) using (process) process.CloseMainWindow();
                return L.T("Quit {0}", quit.App.Name);
            }
            case VoiceStep.OpenUrl link:
                // Only web pages: a spoken address never starts a program.
                if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")) throw new VoiceFailure(L.T("Could not open {0}", link.Url));
                Start(url.AbsoluteUri, link.Url);
                return L.T("Opened {0}", url.Host);
            case VoiceStep.Key key:
                RequireReach();
                Press(key.Chord);
                return L.T(key.Name);
            case VoiceStep.Scroll scroll:
                RequireReach();
                await ScrollAsync(scroll);
                return scroll.Direction is VoiceDirection.Down or VoiceDirection.Right ? L.T("Scrolled down") : L.T("Scrolled up");
            case VoiceStep.Type type:
                if (!await InsertAsync(type.Text)) throw Blocked();
                return L.T("Typed “{0}”", type.Text.Length > 40 ? type.Text[..40] + "…" : type.Text);
            case VoiceStep.Volume volume:
                return Volume(volume);
            case VoiceStep.Media media:
                Tap(media.Kind switch { VoiceMediaKind.PlayPause => 0xB3, VoiceMediaKind.Next => 0xB0, _ => 0xB1 });
                return L.T(media.Kind switch { VoiceMediaKind.PlayPause => "Play/Pause", VoiceMediaKind.Next => "Next track", _ => "Previous track" });
            case VoiceStep.Brightness brightness:
                if (!Brighten(brightness.Up)) throw new VoiceFailure(L.T("This display’s brightness can’t be set from D1V"));
                return L.T(brightness.Up ? "Brighter" : "Dimmer");
            case VoiceStep.Minimize:
                ShowWindow(GetForegroundWindow(), 6);
                return L.T("Minimized");
            case VoiceStep.LockScreen:
                LockWorkStation();
                return L.T("Locked");
            default:
                return "";
        }
    }

    private static void Start(string target, string name)
    {
        try { using var _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException) { throw new VoiceFailure(L.T("Could not open {0}", name)); }
    }

    private static List<Process> Running(VoiceApp app)
    {
        var wanted = VoiceText.Normal(app.Name);
        var found = new List<Process>();
        foreach (var process in Process.GetProcesses())
        {
            var match = false;
            try
            {
                if (process.MainWindowHandle != IntPtr.Zero && process.Id != Environment.ProcessId)
                    match = VoiceText.Normal(process.ProcessName) == wanted || VoiceText.Normal(process.MainModule?.FileVersionInfo.FileDescription ?? "") == wanted
                        // A packaged app's window belongs to the frame host; its title is the app's name.
                        || (process.ProcessName == "ApplicationFrameHost" && VoiceText.Normal(process.MainWindowTitle) == wanted);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException) { }
            if (match) found.Add(process);
            else process.Dispose();
        }
        return found;
    }

    private static void Open(VoiceApp app)
    {
        var running = Running(app);
        try
        {
            if (running.Count > 0 && BringForward(running[0].MainWindowHandle)) return;
        }
        finally { foreach (var process in running) process.Dispose(); }
        Start(app.Path, app.Name);
    }

    /// <summary>D1V is in the background when the user talks: the thread in front lends its right to choose.</summary>
    private static bool BringForward(IntPtr window)
    {
        var current = GetCurrentThreadId();
        var front = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var attached = front != current && AttachThreadInput(current, front, true);
        try
        {
            if (IsIconic(window)) ShowWindow(window, 9);
            BringWindowToTop(window);
            return SetForegroundWindow(window);
        }
        finally { if (attached) AttachThreadInput(current, front, false); }
    }

    // MARK: Keys

    private static Input KeyInput(int key, bool up) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                Key = (ushort)key,
                Flags = (up ? KeyUp : 0) | (key is >= 0x21 and <= 0x2E or 0x5B ? Extended : 0),
            },
        },
    };

    private static void Send(params Input[] inputs)
    {
        if (inputs.Length > 0 && SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == 0) throw Blocked();
    }

    private static void Tap(int key, int times = 1)
    {
        for (var i = 0; i < times; i++) Send(KeyInput(key, false), KeyInput(key, true));
    }

    private static int VirtualKey(string name) => name switch
    {
        "ctrl" => 0x11, "shift" => 0x10, "alt" => 0x12, "win" => 0x5B,
        "return" => 0x0D, "backspace" => 0x08, "escape" => 0x1B, "tab" => 0x09, "space" => 0x20,
        "up" => 0x26, "down" => 0x28, "left" => 0x25, "right" => 0x27, "home" => 0x24, "end" => 0x23, "pageup" => 0x21, "pagedown" => 0x22, "printscreen" => 0x2C,
        "=" => 0xBB, "-" => 0xBD, "," => 0xBC, "." => 0xBE,
        ['f', ..] when int.TryParse(name.AsSpan(1), out var f) && f is >= 1 and <= 12 => 0x6F + f,
        [var c] when char.IsAsciiLetterOrDigit(c) => char.ToUpperInvariant(c),
        _ => throw new VoiceFailure($"Unknown key {name}"),
    };

    private static void Press(string chord)
    {
        var keys = chord.Split('+').Select(VirtualKey).ToArray();
        Send([.. keys.Select(k => KeyInput(k, false)), .. keys.AsEnumerable().Reverse().Select(k => KeyInput(k, true))]);
    }

    public async Task<bool> InsertAsync(string text)
    {
        if (IsOutOfReach(GetForegroundWindow())) return false;
        // Never a line break: Enter sends and approves things.
        var clean = text.Replace("\r", " ").Replace('\n', ' ').Replace('\t', ' ');
        for (var offset = 0; offset < clean.Length; offset += 24)
        {
            var inputs = new List<Input>();
            foreach (var c in clean.AsSpan(offset, Math.Min(24, clean.Length - offset)))
            {
                inputs.Add(new Input { Type = InputKeyboard, Data = new InputUnion { Keyboard = new KeyboardInput { Scan = c, Flags = Unicode } } });
                inputs.Add(new Input { Type = InputKeyboard, Data = new InputUnion { Keyboard = new KeyboardInput { Scan = c, Flags = Unicode | KeyUp } } });
            }
            Send([.. inputs]);
            // Let the app drain its queue now and then; long text must not arrive out of order.
            if (offset + 24 < clean.Length) await Task.Delay(8);
        }
        return true;
    }

    public void CopyText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException) { }
    }

    private static async Task ScrollAsync(VoiceStep.Scroll scroll)
    {
        // The wheel goes to the window under the pointer: it moves there and back.
        var moved = GetCursorPos(out var back) && GetWindowRect(GetForegroundWindow(), out var rect)
            && SetCursorPos((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
        var horizontal = scroll.Direction is VoiceDirection.Left or VoiceDirection.Right;
        var sign = scroll.Direction is VoiceDirection.Up or VoiceDirection.Right ? 1 : -1;
        // One notch is about three lines.
        Send(new Input { Type = InputMouse, Data = new InputUnion { Mouse = new MouseInput { Data = sign * 40 * scroll.Amount, Flags = horizontal ? HWheel : Wheel } } });
        if (!moved) return;
        await Task.Delay(60);
        SetCursorPos(back.X, back.Y);
    }

    private static string Volume(VoiceStep.Volume change)
    {
        switch (change.Kind)
        {
            case VoiceVolumeKind.Up:
                Tap(0xAF, 3);
                return L.T("Volume up");
            case VoiceVolumeKind.Down:
                Tap(0xAE, 3);
                return L.T("Volume down");
            case VoiceVolumeKind.Mute:
                if (!SetMuted(true)) Tap(0xAD);
                return L.T("Muted");
            case VoiceVolumeKind.Unmute:
                SetMuted(false);
                return L.T("Unmuted");
            default:
                SetMuted(false);
                return SetVolume(change.Value) ? L.T("Volume {0}%", change.Value) : throw new VoiceFailure(L.T("This output has no volume control"));
        }
    }

    private static bool Brighten(bool up)
    {
        var monitors = new PhysicalMonitor[1];
        if (!GetPhysicalMonitorsFromHMONITOR(MonitorFromWindow(GetForegroundWindow(), 2), 1, monitors)) return false;
        try
        {
            return GetMonitorBrightness(monitors[0].Handle, out var min, out var now, out var max)
                && SetMonitorBrightness(monitors[0].Handle, (uint)Math.Clamp((int)now + (up ? 1 : -1) * (int)((max - min) / 8), (int)min, (int)max));
        }
        finally { DestroyPhysicalMonitor(monitors[0].Handle); }
    }

    // MARK: Clicking by name

    private sealed record Candidate(IUIAutomationElement Element, string Name, int Rank, int Length);

    /// <summary>
    /// The control named one of <paramref name="names"/> in the window in front, so "点击登录" needs no
    /// model: breadth first with a time budget; the best match wins (exact, then prefix, then part).
    /// </summary>
    public async Task<VoiceControlMatch?> FindControlAsync(IReadOnlyList<string> names)
    {
        var window = GetForegroundWindow();
        var found = Task.Run(() =>
        {
            foreach (var name in names)
                if (Find(window, name) is { } match) return match;
            return null;
        });
        try
        {
            return await Task.WhenAny(found, Task.Delay(TimeSpan.FromSeconds(3))) == found ? await found : null;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    private VoiceControlMatch? Find(IntPtr window, string label)
    {
        var wanted = VoiceText.Normal(label);
        if (wanted.Length == 0) return null;
        var walker = Automation.ControlViewWalker;
        var queue = new Queue<IUIAutomationElement>();
        queue.Enqueue(Automation.ElementFromHandle(window));
        var clock = Stopwatch.StartNew();
        Candidate? best = null;
        for (var visited = 0; queue.Count > 0 && visited < MaxElements && clock.Elapsed < Budget && best is not { Rank: >= 7 }; visited++)
        {
            var element = queue.Dequeue();
            try
            {
                var name = element.CurrentName ?? "";
                var candidate = VoiceText.Normal(name);
                var points = candidate.Length == 0 ? 0 : candidate == wanted ? 3 : candidate.StartsWith(wanted, StringComparison.Ordinal) ? 2
                    : wanted.Length >= 2 && candidate.Contains(wanted, StringComparison.Ordinal) && candidate.Length <= wanted.Length * 4 + 8 ? 1 : 0;
                // Plain text and images only by their exact words: they are everywhere.
                var loose = element.CurrentControlType is not (50020 or 50006);
                if ((points == 3 || (loose && points > 0)) && element.CurrentIsEnabled != 0 && element.CurrentIsOffscreen == 0)
                {
                    var rank = points * 2 + (loose ? 1 : 0);
                    if (best is null || rank > best.Rank || (rank == best.Rank && candidate.Length < best.Length)) best = new(element, name, rank, candidate.Length);
                }
                for (var child = walker.GetFirstChildElement(element); child is not null && clock.Elapsed < Budget; child = walker.GetNextSiblingElement(child))
                    queue.Enqueue(child);
            }
            catch (COMException)
            {
                // The element went away while the window changed.
            }
        }
        return best is null ? null : new VoiceControlMatch(best.Name, best.Element);
    }

    public async Task<string> PressAsync(VoiceControlMatch control)
    {
        RequireReach();
        var element = (IUIAutomationElement)control.Handle;
        var point = await Task.Run<Point?>(() =>
        {
            try
            {
                if (element.GetCurrentPattern(10000) is IUIAutomationInvokePattern invoke) invoke.Invoke();
                else if (element.GetCurrentPattern(10015) is IUIAutomationTogglePattern toggle) toggle.Toggle();
                else if (element.GetCurrentPattern(10010) is IUIAutomationSelectionItemPattern item) item.Select();
                else if (element.GetCurrentPattern(10005) is IUIAutomationExpandCollapsePattern expand) expand.Expand();
                else if (element.CurrentControlType == Edit) element.SetFocus();
                else
                {
                    // No action of its own (a custom view): click its middle.
                    var r = element.CurrentBoundingRectangle;
                    return r.right > r.left ? new Point { X = (r.left + r.right) / 2, Y = (r.top + r.bottom) / 2 } : throw new VoiceFailure(L.T("No “{0}” in this window", control.Name));
                }
                return null;
            }
            catch (COMException) { throw new VoiceFailure(L.T("No “{0}” in this window", control.Name)); }
        });
        if (point is { } at)
        {
            var restore = GetCursorPos(out var back);
            SetCursorPos(at.X, at.Y);
            Send(new Input { Type = InputMouse, Data = new InputUnion { Mouse = new MouseInput { Flags = 0x0002 } } },
                new Input { Type = InputMouse, Data = new InputUnion { Mouse = new MouseInput { Flags = 0x0004 } } });
            await Task.Delay(60);
            if (restore) SetCursorPos(back.X, back.Y);
        }
        return L.T("Clicked “{0}”", control.Name);
    }
}
