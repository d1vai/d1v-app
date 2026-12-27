namespace D1V.Core.ComputerUse;

/// <summary>One UI Automation element, as it is at the moment it was asked for.</summary>
/// <param name="Token">The driver's handle to it.</param>
/// <param name="Key">Stays the same while the element exists (its runtime id).</param>
/// <param name="Window">The top-level window it is in.</param>
public sealed record ComputerElement(object Token, string Key, long Window, ComputerNode Node, ComputerRect Bounds)
{
    public string? ClassName { get; init; }
    public string? AutomationId { get; init; }
    public string? Help { get; init; }
    /// <summary>Inside a dialog window.</summary>
    public bool InDialog { get; init; }
    /// <summary>Part of a web page or web-based editor, where Return usually sends.</summary>
    public bool IsWeb { get; init; }
}

public sealed record ComputerTree(IReadOnlyList<ComputerElement> Elements, bool Truncated);

public sealed record ComputerInstalledApp(ComputerAppIdentity App);

/// <summary>What the driver can ask an element to do without the mouse or keyboard.</summary>
public enum ComputerElementOperation { Invoke, Toggle, Select, ExpandCollapse }

/// <summary>
/// The system side of computer use (UI Automation, SendInput, window capture). It only reads and
/// does; every rule about what may be read or done is above it, so the rules are tested with a fake.
/// </summary>
public interface IComputerDriver
{
    /// <summary>A UAC prompt, the lock screen or another secure desktop has the input.</summary>
    bool SecureDesktop { get; }
    /// <summary>Visible top-level windows with a title, front to back.</summary>
    IReadOnlyList<ComputerWindow> Windows();
    ComputerWindow? Window(long handle);
    long ForegroundWindow { get; }
    /// <summary>The top-level window that would receive a click at a screen point.</summary>
    long WindowAt(double x, double y);
    /// <summary>Time since the user's own last input; input the driver injects does not count.</summary>
    TimeSpan UserIdle { get; }

    ComputerInstalledApp? FindInstalled(string name);
    void Launch(ComputerInstalledApp app);

    ComputerTree ReadTree(long window, int maxNodes, TimeSpan budget, CancellationToken cancellationToken);
    /// <summary>The element as it is now; null when it is gone.</summary>
    ComputerElement? Describe(object token);
    ComputerElement? Focused();
    ComputerElement? ElementAt(double x, double y);
    /// <summary>The element's text value; never asked of a password field.</summary>
    string? Value(object token);
    /// <summary>The selected text of a field, or null when it holds no text selection.</summary>
    string? SelectedText(object token);
    IReadOnlyList<ComputerElement> MenuBar(long window);
    /// <summary>Opens a menu or drop-down and returns its items.</summary>
    IReadOnlyList<ComputerElement> Expand(object token);
    void Collapse(object token);

    /// <summary>False when the element has no such pattern.</summary>
    bool Perform(object token, ComputerElementOperation operation);
    bool SetFocus(object token);
    /// <summary>False when the element's value cannot be set.</summary>
    bool SetValue(object token, string value);
    bool Scroll(object token, ComputerDirection direction, int lines);

    Task<byte[]> CaptureAsync(long window, ComputerImageGeometry geometry, double quality, CancellationToken cancellationToken);

    // Injected input. The caller has checked the target immediately before each of these.
    bool Activate(long window);
    void Click(double x, double y, int count);
    void Wheel(double x, double y, ComputerDirection direction, int lines);
    void SendKey(ComputerKeyChord chord);
    void SendText(string text);
}
