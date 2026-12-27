using System.Diagnostics;
using System.Runtime.InteropServices;
using D1V.Core.Voice;

namespace D1V.Platform.Voice;

/// <summary>
/// Watches the keyboard for the talk key, in every app, with a low-level keyboard hook on its own
/// thread. Read-only: every key is passed on, nothing is kept or logged. Installed only while voice
/// control is on. Windows does not show a lower process the keys typed into an elevated window.
/// </summary>
public sealed class VoiceKeyboardHook : IDisposable
{
    private const int WhKeyboardLl = 13, WmKeydown = 0x100, WmSyskeydown = 0x104, WmKeyup = 0x101, WmSyskeyup = 0x105, WmQuit = 0x12;
    private const int Injected = 0x10, AltGrScanCode = 0x21D;
    private const int VkEscape = 0x1B, VkRControl = 0xA3, VkRMenu = 0xA5, VkLShift = 0xA0, VkRShift = 0xA1, VkLControl = 0xA2, VkLMenu = 0xA4, VkLWin = 0x5B, VkRWin = 0x5C;

    private readonly Action<VoiceKeyOutput> _output;
    private readonly Action _escape, _doubleEscape;
    private readonly object _gate = new();
    private readonly VoiceDoubleEscape _double = new();
    private VoiceHoldRecognizer _hold = new();
    private HookProc? _proc;
    private Thread? _thread;
    private uint _threadId;
    private Timer? _stuck;
    private bool _escapeDown;
    private volatile VoiceHotkey _hotkey;

    /// <summary>The callbacks are raised on the hook's thread: post them to where they belong.</summary>
    public VoiceKeyboardHook(Action<VoiceKeyOutput> output, Action escape, Action doubleEscape) =>
        (_output, _escape, _doubleEscape) = (output, escape, doubleEscape);

    public bool IsRunning => _thread is not null;

    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public void Start(VoiceHotkey hotkey)
    {
        if (hotkey != _hotkey) lock (_gate) _hold = new VoiceHoldRecognizer();
        _hotkey = hotkey;
        if (_thread is not null) return;
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _proc = OnKey;
            PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);
            var hook = SetWindowsHookExW(WhKeyboardLl, _proc, GetModuleHandleW(null), 0);
            ready.Set();
            while (GetMessageW(out var message, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(ref message);
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
        }) { IsBackground = true, Name = "D1V voice key" };
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
        _stuck = new Timer(_ =>
        {
            VoiceKeyOutput output;
            lock (_gate) output = _hold.Tick(Now);
            Emit(output);
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public void Stop()
    {
        _stuck?.Dispose();
        _stuck = null;
        if (_thread is null) return;
        PostThreadMessageW(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        lock (_gate) _hold = new VoiceHoldRecognizer();
    }

    /// <summary>Ends the hold in progress as if another key had been pressed (the pill was closed).</summary>
    public void CancelHold()
    {
        VoiceKeyOutput output;
        lock (_gate) output = _hold.OtherKey();
        Emit(output);
    }

    public void Dispose() => Stop();

    private void Emit(VoiceKeyOutput output)
    {
        if (output.Kind != VoiceKeyKind.None) _output(output);
    }

    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            try { Read((int)wParam, Marshal.PtrToStructure<KeyData>(lParam)); }
            catch (Exception) { /* a key must never be lost to a failure here */ }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private void Read(int message, KeyData key)
    {
        // Keys other programs post (and the Ctrl that AltGr fakes) are not the user's.
        if ((key.Flags & Injected) != 0 || key.ScanCode == AltGrScanCode) return;
        var down = message is WmKeydown or WmSyskeydown;
        if (!down && message is not (WmKeyup or WmSyskeyup)) return;
        var talk = _hotkey == VoiceHotkey.RightAlt ? VkRMenu : VkRControl;
        VoiceKeyOutput output;
        if (key.VirtualKey == talk)
        {
            // Held together with another modifier it is a shortcut, not talking.
            if (down && new[] { VkLShift, VkRShift, VkLControl, VkRControl, VkLMenu, VkRMenu, VkLWin, VkRWin }.Any(m => m != talk && Down(m))) return;
            lock (_gate) output = _hold.Hotkey(down, Now);
        }
        else if (down) lock (_gate) output = _hold.OtherKey();
        else output = default;
        Emit(output);
        // Locking the PC ends hands-free listening, as Esc does: the indicator would be out of sight.
        if (down && key.VirtualKey == 'L' && (Down(VkLWin) || Down(VkRWin))) _escape();
        if (key.VirtualKey != VkEscape) return;
        if (down && !_escapeDown)
        {
            _escape();
            bool twice;
            lock (_gate) twice = _double.Escape(Now);
            if (twice) _doubleEscape();
        }
        _escapeDown = down;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyData
    {
        public int VirtualKey;
        public int ScanCode;
        public int Flags;
        public int Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam, LParam;
        public uint Time;
        public int X, Y;
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Message message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref Message message);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint thread, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
}
