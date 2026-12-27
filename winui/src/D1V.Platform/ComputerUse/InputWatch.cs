using System.Diagnostics;
using System.Runtime.InteropServices;
using static D1V.Platform.ComputerUse.ComputerNative;

namespace D1V.Platform.ComputerUse;

/// <summary>
/// Low-level keyboard and mouse hooks on their own thread while computer use is on: when the user
/// last did something (D1V's own injected input, marked with <see cref="Marker"/>, does not count),
/// and, while armed, Esc as the stop key. Only times and the Esc key are looked at.
/// </summary>
internal sealed class InputWatch : IDisposable
{
    /// <summary>dwExtraInfo of every input D1V injects.</summary>
    public static readonly IntPtr Marker = 0x44315643;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private uint _threadId;
    private long _lastUser = Stopwatch.GetTimestamp();
    private Action? _stop;
    private bool _swallowUp;

    public InputWatch()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "D1V computer use input" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    public bool Hooked { get; private set; }
    public TimeSpan UserIdle => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastUser));

    /// <summary>Esc calls <paramref name="stop"/> and goes nowhere else; null lets Esc through again.</summary>
    public bool Arm(Action? stop)
    {
        Volatile.Write(ref _stop, stop);
        return Hooked;
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        HookProc keyboard = Keyboard, mouse = Mouse;
        var keyboardHook = SetWindowsHookExW(WH_KEYBOARD_LL, keyboard, IntPtr.Zero, 0);
        var mouseHook = SetWindowsHookExW(WH_MOUSE_LL, mouse, IntPtr.Zero, 0);
        Hooked = keyboardHook != IntPtr.Zero && mouseHook != IntPtr.Zero;
        _ready.Set();
        while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }
        if (keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(keyboardHook);
        if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
        Hooked = false;
        GC.KeepAlive(keyboard);
        GC.KeepAlive(mouse);
    }

    private IntPtr Keyboard(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var key = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (key.dwExtraInfo != Marker)
            {
                Interlocked.Exchange(ref _lastUser, Stopwatch.GetTimestamp());
                if (key.vkCode == 0x1B)
                {
                    var down = wParam is WM_KEYDOWN or WM_SYSKEYDOWN;
                    if (down && Volatile.Read(ref _stop) is { } stop)
                    {
                        _swallowUp = true;
                        ThreadPool.QueueUserWorkItem(_ => stop());
                        return 1;
                    }
                    if (!down && _swallowUp)
                    {
                        _swallowUp = false;
                        return 1;
                    }
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private IntPtr Mouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam).dwExtraInfo != Marker)
            Interlocked.Exchange(ref _lastUser, Stopwatch.GetTimestamp());
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    public void Dispose()
    {
        Volatile.Write(ref _stop, null);
        if (_threadId != 0) PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }
}
