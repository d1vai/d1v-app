using D1V.Core.ComputerUse;
using D1V.Core.Json;
using D1V.Core.Protocol;

namespace D1V.Core.Tests;

/// <summary>A PC with windows made of elements; records every input that reaches it.</summary>
internal sealed class FakeComputer : IComputerDriver
{
    public sealed class Element
    {
        public required string Key;
        public required string Role;
        public string? Name;
        public string Value = "";
        public bool Secure;
        public string? ClassName;
        public string? AutomationId;
        public bool InDialog;
        public bool IsWeb;
        public long Window = 1;
        public int ValueReads;
    }

    public readonly List<ComputerWindow> Open = [];
    public readonly List<Element> Elements = [];
    public readonly List<string> Sent = [];
    public readonly Dictionary<string, ComputerAppIdentity> Installed = new(StringComparer.OrdinalIgnoreCase);
    public Element? Focus;
    public long Front = 1;
    public long? Covering;
    public bool Secure;
    public TimeSpan Idle = TimeSpan.FromMinutes(1);
    public Action<string>? AfterInput;

    public static ComputerAppIdentity App(string exe, string? name = null, string? original = null, bool own = false) =>
        new($@"C:\Apps\{exe}", name ?? Path.GetFileNameWithoutExtension(exe), original, own);

    public ComputerWindow Add(long handle, ComputerAppIdentity app, string title = "Window", string className = "Win", bool elevated = false)
    {
        var window = new ComputerWindow(handle, (int)handle * 10, title, className, new(0, 0, 800, 600), app) { IsElevated = elevated };
        Open.Add(window);
        return window;
    }

    public Element Add(string key, string role, string? name = null, long window = 1)
    {
        var element = new Element { Key = key, Role = role, Name = name, Window = window };
        Elements.Add(element);
        return element;
    }

    private void Input(string what)
    {
        Sent.Add(what);
        AfterInput?.Invoke(what);
    }

    private ComputerElement Wrap(Element e, int depth = 1) => new(e, e.Key, e.Window,
        new ComputerNode
        {
            Depth = depth,
            Role = e.Role,
            Subrole = e.Secure ? ComputerRoles.SecureSubrole : null,
            Title = e.Name,
            // Deliberately leaked here: the rules above must drop a password's value themselves.
            Value = e.Value,
            Focused = ReferenceEquals(Focus, e),
        }, new(10, 10, 100, 20))
    {
        ClassName = e.ClassName, AutomationId = e.AutomationId, InDialog = e.InDialog, IsWeb = e.IsWeb,
    };

    public bool SecureDesktop => Secure;
    public IReadOnlyList<ComputerWindow> Windows() => Open.ToList();
    public ComputerWindow? Window(long handle) => Open.FirstOrDefault(w => w.Handle == handle);
    public long ForegroundWindow => Front;
    public long WindowAt(double x, double y) => Covering ?? Front;
    public TimeSpan UserIdle => Idle;
    public ComputerInstalledApp? FindInstalled(string name) => Installed.TryGetValue(name, out var app) ? new(app) : null;
    public void Launch(ComputerInstalledApp app) => Input("launch " + app.App.ExeName);
    public ComputerTree ReadTree(long window, int maxNodes, TimeSpan budget, CancellationToken cancellationToken) =>
        new(Elements.Where(e => e.Window == window).Select(e => Wrap(e)).ToList(), false);
    public ComputerElement? Describe(object token) => Elements.Contains((Element)token) ? Wrap((Element)token) : null;
    public ComputerElement? Focused() => Focus is null ? null : Wrap(Focus);
    public ComputerElement? ElementAt(double x, double y) => Elements.FirstOrDefault(e => e.Window == Front) is { } e ? Wrap(e) : null;
    public string? Value(object token)
    {
        var element = (Element)token;
        element.ValueReads++;
        return element.Value;
    }
    public string? SelectedText(object token) => ((Element)token).Value;
    public IReadOnlyList<ComputerElement> MenuBar(long window) => [];
    public IReadOnlyList<ComputerElement> Expand(object token) => [];
    public void Collapse(object token) { }
    public bool Perform(object token, ComputerElementOperation operation)
    {
        Input($"{operation} {((Element)token).Key}");
        return true;
    }
    public bool SetFocus(object token)
    {
        Focus = (Element)token;
        Input("focus " + Focus.Key);
        return true;
    }
    public bool SetValue(object token, string value)
    {
        ((Element)token).Value = value;
        Input("set " + ((Element)token).Key);
        return true;
    }
    public bool Scroll(object token, ComputerDirection direction, int lines)
    {
        Input("scroll");
        return true;
    }
    public Task<byte[]> CaptureAsync(long window, ComputerImageGeometry geometry, double quality, CancellationToken cancellationToken) =>
        Task.FromResult(new byte[] { 0xFF, 0xD8 });
    public bool Activate(long window)
    {
        Front = window;
        return true;
    }
    public void Click(double x, double y, int count) => Input("click");
    public void Wheel(double x, double y, ComputerDirection direction, int lines) => Input("wheel");
    public void SendKey(ComputerKeyChord chord) => Input("key " + chord.Display);
    public void SendText(string text) => Input("text " + text);
}

internal sealed class FakeSurface : IComputerUseSurface
{
    public bool Allow = true;
    public bool Armed = true;
    public readonly List<ComputerAccessRequest> Asked = [];
    public Func<CancellationToken, Task<bool>>? Ask;

    public Task<bool> AskAccessAsync(ComputerAccessRequest request, CancellationToken cancellationToken)
    {
        Asked.Add(request);
        return Ask?.Invoke(cancellationToken) ?? Task.FromResult(Allow);
    }

    public Task<bool> ArmAsync(CancellationToken cancellationToken) => Task.FromResult(Armed);
}

/// <summary>A provider over the fakes, with one Notepad-like window open and its text box focused.</summary>
internal sealed class ComputerRig
{
    public readonly FakeComputer Pc = new();
    public readonly FakeSurface Surface = new();
    public readonly ComputerUseProvider Provider;
    public readonly FakeComputer.Element Box;

    public ComputerRig(bool enabled = true)
    {
        Provider = new(Pc, Surface, new(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(150), TimeSpan.Zero)) { Enabled = enabled };
        Pc.Add(1, FakeComputer.App("notes.exe", "Notes"), "Draft");
        Box = Pc.Add("box", "AXTextArea", "Body");
        Pc.Focus = Box;
    }

    public Task<LocalProviderResult> Call(string tool, string arguments = "{}", string session = "s1") =>
        Provider.AnswerAsync(new(session, tool, JsonValue.Parse(arguments)), CancellationToken.None);

    public Task<LocalProviderResult> Grant(string app = "Notes") =>
        Call("computer_request_access", $$"""{"apps":["{{app}}"],"reason":"test"}""");

    public Task<LocalProviderResult> Act(string actions, string app = "Notes") =>
        Call("computer_act", $$"""{"app":"{{app}}","actions":[{{actions}}]}""");

    /// <summary>The ref the outline gave the element with this name.</summary>
    public async Task<string> RefOf(string name, string app = "Notes")
    {
        var outline = await Call("computer_snapshot", $$"""{"app":"{{app}}","full":true}""");
        var line = outline.Output.Split('\n').First(l => l.Contains(name, StringComparison.Ordinal) && l.Contains("[e", StringComparison.Ordinal));
        var start = line.IndexOf("[e", StringComparison.Ordinal) + 1;
        return line[start..line.IndexOf(']', start)];
    }
}
