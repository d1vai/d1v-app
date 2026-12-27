namespace D1V.Platform.Tray;

/// <summary>
/// Test seam (<c>D1V_TEST_TRAY_FILE</c>, isolated test instances only): an isolated instance puts no
/// icon in the notification area, so this one takes what the icon would send from <c>&lt;file&gt;</c>:
/// <c>menu</c> (write the menu as it would open to <c>&lt;file&gt;.shown</c>, one "id, enabled, title"
/// line per item, tab separated, "-" for a separator), <c>activate</c> (a left click) or a menu item's id.
/// </summary>
public sealed class FileTrayIconService(string file) : ITrayIconService
{
    private Timer? _timer;
    private SynchronizationContext? _ui;
    private Func<IReadOnlyList<TrayMenuItem>>? _menu;

    public bool IsVisible { get; private set; }
    public event Action? Activated;
    public event Action<int>? MenuItemInvoked;

    public void Show(string tooltip, Func<IReadOnlyList<TrayMenuItem>> menu)
    {
        _ui = SynchronizationContext.Current;
        _menu = menu;
        IsVisible = true;
        _timer ??= new Timer(_ => Read(), null, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300));
    }

    public void Hide()
    {
        IsVisible = false;
        _timer?.Dispose();
        _timer = null;
    }

    public void SetTooltip(string tooltip) { }

    private void Read()
    {
        string command;
        try
        {
            if (!File.Exists(file)) return;
            command = File.ReadAllText(file).Trim();
            File.Delete(file);
        }
        catch (IOException) { return; }
        _ui?.Post(_ => Run(command), null);
    }

    private void Run(string command)
    {
        if (command == "activate") Activated?.Invoke();
        else if (int.TryParse(command, out var id)) MenuItemInvoked?.Invoke(id);
        else if (command == "menu" && _menu is not null)
            File.WriteAllLines(file + ".shown", _menu().Select(i => i.IsSeparator ? "-" : $"{i.Id}\t{i.Enabled}\t{i.Title}"));
    }
}
