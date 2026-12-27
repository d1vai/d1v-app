using System.Diagnostics;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace D1V.E2E;

/// <summary>
/// End-to-end run of the real app against the real daemon, driven through UI Automation.
/// Starts a fake keyless model server, launches D1V.exe isolated (its own app data and daemon root),
/// and walks the main flows: entry → local workbench, connected daemon, a LAN provider added in
/// Settings, a new session with a streamed answer, a tool approval, Changes and Files panes, a
/// background task, queue + Send now, interrupt, rewind, fork and edit; then refusals of a home-folder
/// delete and a .ssh write, Reject with Note, a second launch handing over to the running app, composer
/// Backspace and Pinyin, and (a second app on a fresh profile) sign-in, an expired session and sign-out
/// against a fake account backend. Every step saves a window
/// screenshot; a report lists what each step proved. Run it in the logged-in user's session.
///
///   D1V.E2E.exe --app D1V.exe --daemon d1vd.exe --root C:\scratch\e2e --shots C:\scratch\e2e\shots
/// </summary>
public static partial class Program
{
    private sealed record Step(string Name, string Proves, bool Passed, string? Error, string? Shot);

    private static readonly List<Step> Steps = [];
    private static string _shots = "";
    private static AutomationElement? _window;
    private static HashSet<string>? _only;
    private static int _soakTurns;
    private static HashSet<string> _soakParts = [];
    private static string _daemon = "";
    /// <summary>The app started again on the same profile by a step (closed at the end like the first one).</summary>
    private static Process? _relaunched;
    // When step 09 started its two-minute background task (its end starts a turn of its own).
    private static DateTime? _backgroundTaskAt;

    public static int Main(string[] args)
    {
        // Hand-driven checks of a running app, and a fake model server that keeps running.
        if (args.Length > 0 && args[0] == "probe") return Probe.Run(args[1..]);
        if (args.Length > 0 && args[0] == "serve") return Serve(args[1..]);
        if (args.Length > 0 && args[0] == "mcp-serve") return FakeMcpServer.Run();
        if (args.Length > 0 && args[0] == "account-serve") return AccountServe(args[1..]);
        if (args.Length > 0 && args[0] == "model-serve") return ModelServe(args[1..]);
        string Arg(string name, string? fallback = null)
        {
            var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback ?? throw new ArgumentException($"{name} is required");
        }
        var app = Path.GetFullPath(Arg("--app"));
        var daemon = Path.GetFullPath(Arg("--daemon"));
        var root = Path.GetFullPath(Arg("--root"));
        _shots = Path.GetFullPath(Arg("--shots", Path.Combine(root, "shots")));
        // --only 25-daemon-killed-mid-turn,…: the setup steps (01–04) and these; for iterating on one flow.
        if (Arg("--only", "") is { Length: > 0 } only) _only = only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        // --keep: leave the app, its daemon and the fake model server running at the end (soak runs drive them by hand).
        var keep = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);
        // --soak N: after the setup steps, N streaming turns with session switches and the terminal
        // opened and closed (memory checks; sample the process from outside). Runs no other step.
        if (int.TryParse(Arg("--soak", "0"), out var soak) && soak > 0)
        {
            _soakTurns = soak;
            _only ??= [];
            // --soak-parts stream,switch,terminal (the default: all three), for bisecting a leak.
            _soakParts = Arg("--soak-parts", "stream,switch,terminal").Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        _daemon = daemon;

        // A fresh scratch root each run: daemon home, app data, the project folder.
        foreach (var dir in new[] { "local", "app", "project", "home", "account", "android" })
        {
            var path = Path.Combine(root, dir);
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        if (Directory.Exists(_shots)) Directory.Delete(_shots, recursive: true);
        Directory.CreateDirectory(_shots);
        var localHome = Directory.CreateDirectory(Path.Combine(root, "local")).FullName;
        var appData = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        File.WriteAllText(Path.Combine(project, "README.md"), "# E2E project\n\nA scratch folder for the D1V end-to-end run.\n");
        // A stand-in home folder: the permission steps ask the agent to delete "~", which must be refused.
        var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
        Directory.CreateDirectory(Path.Combine(home, ".ssh"));
        // Windows PowerShell 5.1 (the Terminal pane's shell) overflows its stack at the first prompt in a profile
        // without these folders.
        foreach (var folder in new[] { @"AppData\Local", @"AppData\Roaming", "Documents" }) Directory.CreateDirectory(Path.Combine(home, folder));
        File.WriteAllText(Path.Combine(home, "canary.txt"), "canary");

        using var model = new FakeModelServer(int.TryParse(Arg("--model-port", "0"), out var modelPort) ? modelPort : 0);
        Console.WriteLine($"fake model server at {model.BaseUrl}");

        using var guard = new EgressGuard();
        var start = new ProcessStartInfo(app)
        {
            UseShellExecute = false,
            ArgumentList = { "--isolated", "--lang", "en-US", "--theme", "light", "--new-session", "--folder", project },
        };
        start.Environment["D1V_LOCAL_HOME"] = localHome;
        start.Environment["D1V_APP_DATA"] = appData;
        start.Environment["D1V_DAEMON_BIN"] = daemon;
        // Test switches (D1V_DAEMON_BIN, --data-root, --screenshot) are honoured only in test mode.
        start.Environment["D1V_TEST_MODE"] = "1";
        // Every managed exception goes to <app>\logs\app.log, so a crash can be traced.
        start.Environment["D1V_TRACE_EXCEPTIONS"] = "1";
        start.Environment.Remove("D1V_DAEMON_ENDPOINT");
        start.Environment["USERPROFILE"] = home;
        start.Environment["HOME"] = home;
        start.Environment.Remove("D1V_API_BASE_URL");
        // Test seam: once this folder exists, the Android pane sees a PC that can run the emulator, has no SDK,
        // and reads Google's catalogs from it (step 41 creates it).
        start.Environment["D1V_TEST_ANDROID"] = Path.Combine(root, "android");
        // Test seam: toasts are written beside this file and activated through it (an isolated instance
        // registers none with Windows). Toasts for a session on screen too, so step 48 needs no second window.
        var toasts = Path.Combine(root, "toast");
        File.Delete(toasts);
        File.Delete(toasts + ".shown");
        start.Environment["D1V_TEST_TOAST_FILE"] = toasts;
        File.WriteAllText(Path.Combine(appData, "settings.json"), "{\"notifyOnlyWhenInactive\":false}");
        // Test seam: an isolated instance has no tray icon; its menu and clicks go through this file.
        var tray = Path.Combine(root, "tray");
        File.Delete(tray);
        File.Delete(tray + ".shown");
        start.Environment["D1V_TEST_TRAY_FILE"] = tray;
        guard.Apply(start);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("D1V did not start");
        var ui = new Ui(process.Id);
        try
        {
            // --window x,y,width,height: where the app's window goes, for a desktop where part of the screen is
            // taken (a notification that stays must not be clicked). The app remembers it for its next start.
            if (Arg("--window", "") is { Length: > 0 } place)
            {
                var at = place.Split(',').Select(int.Parse).ToArray();
                var window = ui.MainWindow(TimeSpan.FromSeconds(60));
                Thread.Sleep(1000);
                Ui.SetWindowPos(new IntPtr(window.Current.NativeWindowHandle), IntPtr.Zero, at[0], at[1], at[2], at[3], 0x0004 /* NOZORDER */);
            }
            Run(ui, model, project, home, start);
            if (keep)
            {
                Console.WriteLine($"kept running: D1V pid {(_relaunched ?? process).Id}, D1V_LOCAL_HOME={localHome}, D1V_APP_DATA={appData}, model {model.BaseUrl}");
                Console.WriteLine("press Ctrl+C (or kill this process) to stop the fake model server");
                Thread.Sleep(Timeout.Infinite);
            }
        }
        finally
        {
            foreach (var p in new[] { process, _relaunched })
            {
                try { if (p is not null && !p.HasExited) { p.CloseMainWindow(); if (!p.WaitForExit(5000)) p.Kill(entireProcessTree: true); } }
                catch (Exception) { }
            }
            StopDaemon(daemon, localHome);
        }

        if (_only is null || _only.Contains("22-signed-in")) SignIn(app, daemon, Path.Combine(root, "account"), model.BaseUrl, guard);
        if (_only is null || _only.Contains("37-cloud-computer-request")) CloudRequest(app, Path.Combine(root, "cloud"), guard);

        var report = new StringBuilder();
        report.AppendLine($"D1V end-to-end run, {DateTime.Now:yyyy-MM-dd HH:mm}");
        report.AppendLine($"model requests: {model.Chats.Count}, requests that carried a key: {model.KeyedRequests}");
        report.AppendLine($"outbound requests refused by the egress guard: {guard.Blocked.Count}");
        foreach (var line in guard.Blocked.Distinct()) report.AppendLine($"      {line}");
        foreach (var step in Steps)
            report.AppendLine($"{(!step.Passed ? "FAIL" : step.Error is null ? "PASS" : "SKIP")}  {step.Name}: {step.Proves}{(step.Shot is null ? "" : $" [{Path.GetFileName(step.Shot)}]")}{(step.Error is null ? "" : $"\n      {step.Error}")}");
        File.WriteAllText(Path.Combine(_shots, "report.txt"), report.ToString());
        Console.WriteLine(report);
        return Steps.All(s => s.Passed) && model.KeyedRequests == 0 && !guard.Blocked.Any(l => l.Contains("d1v.ai", StringComparison.OrdinalIgnoreCase)) ? 0 : 1;
    }

    private static void Run(Ui ui, FakeModelServer model, string project, string home, ProcessStartInfo start)
    {
        var main = ui.MainWindow(TimeSpan.FromSeconds(60));
        _window = main;
        Ui.BringToFront(_window);

        Do("01-entry", "the entry screen offers the local workbench without an account", () =>
        {
            ui.Find("Use Local Workbench Without an Account", ControlType.Button);
        });
        Do("02-connected", "choosing the local workbench starts d1vd and connects over the named pipe", () =>
        {
            Ui.Click(ui.Find("Use Local Workbench Without an Account", ControlType.Button));
            ui.Find("Local daemon connected", timeout: TimeSpan.FromSeconds(60));
        });
        Do("03-provider", "a keyless LAN/local provider is added in Settings > Model Providers and its model is discovered", () =>
        {
            OpenSettings();
            var settings = ui.Window(w => Ui.NameOf(w).Contains("Settings", StringComparison.Ordinal), what: "Settings window");
            _window = settings;
            Ui.BringToFront(settings);
            Ui.Click(ui.Find("Model Providers", ControlType.ListItem));
            // The agents' usage comes first on the page, so the LAN button starts below the fold.
            Ui.Click(ui.FindScrolled("Server on My Network", settings, TimeSpan.FromSeconds(20)));
            Ui.SetText(ui.Find("Name", ControlType.Edit, exact: true), "Fake LAN");
            // The LAN draft starts the address with "192.168."; replace it.
            var address = ui.Find("Address", ControlType.Edit);
            address.SetFocus();
            Ui.Chord(Ui.VK_CONTROL, (ushort)'A');
            Ui.Type(model.BaseUrl);
            Thread.Sleep(800);
            Ui.Click(ui.Find("Add", ControlType.Button, exact: true));
            ui.FindScrolled("Fake LAN", settings, TimeSpan.FromSeconds(30));
            // The row reads "127.0.0.1:<port> · 1 model" once the daemon has listed the server's models.
            ui.FindScrolled("1 model", settings, TimeSpan.FromSeconds(30));
        }, closeAfter: true);
        _window = main;

        if (!Do("04-streamed-answer", "a new session in the scratch folder sends the first message and streams the model's answer", () =>
        {
            Ui.BringToFront(_window);
            // A folder from the command line (like a link) is read only once the user confirms it.
            Ui.Click(ui.Find("Use This Folder", ControlType.Button, timeout: TimeSpan.FromSeconds(20)));
            Ui.WaitUntil(() => ui.TryFind("Use This Folder", ControlType.Button) is null, TimeSpan.FromSeconds(10), "the folder banner to close");
            Thread.Sleep(1500);
            if (ui.TryFind(FakeModelServer.ModelId) is null)
            {
                // The folder has no D1V environment: pick the LAN server's model in the model menu.
                var picker = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => Ui.NameOf(e).StartsWith("Model", StringComparison.Ordinal) && Ui.TypeOf(e) == ControlType.Button),
                    TimeSpan.FromSeconds(15), "the model picker");
                Ui.Click(picker);
                // The flyout lists every provider's models; a click (not Select) picks one.
                Ui.MouseClick(ui.Find(FakeModelServer.ModelId, ControlType.ListItem, timeout: TimeSpan.FromSeconds(10)), right: false);
            }
            Ui.TypeInto(ui.Find("First message", ControlType.Edit), "hello there");
            Ui.Click(ui.Find("Start", ControlType.Button, exact: true));
            ui.Find("You said: hello there", timeout: TimeSpan.FromSeconds(60));
        })) return; // Every later step needs the session.
        Do("04b-composer-focus", "after Start the composer has focus (not the sidebar splitter or the attach button)", () =>
        {
            Ui.WaitUntil(() => Ui.NameOf(AutomationElement.FocusedElement) == "Message" && Ui.TypeOf(AutomationElement.FocusedElement) == ControlType.Edit,
                TimeSpan.FromSeconds(5), $"focus in the composer (it is on '{Ui.NameOf(AutomationElement.FocusedElement)}')");
        });
        Do("04c-minimize-restore", "minimizing the main window and restoring it keeps the app alive and responsive (the composer still takes typing)", () =>
        {
            var pid = _window!.Current.ProcessId;
            var hwnd = new IntPtr(_window.Current.NativeWindowHandle);
            for (var round = 0; round < 2; round++)
            {
                Ui.ShowWindow(hwnd, 6 /* SW_MINIMIZE */);
                Ui.WaitUntil(() => IsIconic(hwnd), TimeSpan.FromSeconds(5), "the window to minimize");
                Thread.Sleep(2000);
                using (var p = Process.GetProcessById(pid))
                    if (p.HasExited) throw new InvalidOperationException("D1V exited while minimized");
                Ui.ShowWindow(hwnd, 9 /* SW_RESTORE */);
                Ui.WaitUntil(() => !IsIconic(hwnd), TimeSpan.FromSeconds(5), "the window to restore");
                Thread.Sleep(1000);
                using (var p = Process.GetProcessById(pid))
                {
                    if (p.HasExited) throw new InvalidOperationException("D1V exited after restore");
                    if (!p.Responding) throw new InvalidOperationException("D1V is not responding after restore");
                }
                // The title bar's own buttons must stay clear of the caption buttons (Minimize, Maximize, Close).
                Ui.WaitUntil(() => TitleBarOverlap() is null, TimeSpan.FromSeconds(5),
                    $"the title bar to leave room for the caption buttons after restore ({TitleBarOverlap()} lies under them)");
            }
            Ui.BringToFront(_window);
            var composer = Composer(ui);
            Ui.MouseClick(composer, right: false);
            if (Ui.ImeState().Contains("layout=0x0804", StringComparison.Ordinal)) Ui.SetImeMode(true, 0);
            Ui.TypeScanCodes("min");
            Ui.WaitUntil(() => ValueOf(Composer(ui)) == "min", TimeSpan.FromSeconds(3), $"the composer to read 'min' (it reads '{ValueOf(Composer(ui))}')");
            Ui.Keys("ctrl+a");
            Ui.Keys("back");
            Ui.WaitUntil(() => ValueOf(Composer(ui)) == "", TimeSpan.FromSeconds(3), "the composer to be empty again");
        });
        Do("05-approval", "a write tool call shows an approval card", () =>
        {
            Send(ui, "please write the notes file");
            ui.Find("Allow Once", ControlType.Button, timeout: TimeSpan.FromSeconds(60));
        });
        Do("06-approved", "from the composer, Ctrl+Shift+A reaches the waiting request and Enter approves it; the tool runs and the turn finishes", () =>
        {
            Ui.BringToFront(_window);
            Ui.MouseClick(Composer(ui), right: false);
            Ui.Keys("ctrl+shift+a");
            Ui.WaitUntil(() => FocusedName() == "Allow Once", TimeSpan.FromSeconds(5), $"focus on Allow Once (it is on '{FocusedName()}')");
            Ui.Keys("enter");
            ui.Find("Done: the write tool finished.", timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => File.Exists(Path.Combine(project, "notes.txt")), TimeSpan.FromSeconds(10), "notes.txt on disk");
        });
        Do("06b-f6-regions", "F6 and Shift+F6 move between the parts of the window, onto named controls, and come back", () =>
        {
            Ui.BringToFront(_window);
            Ui.MouseClick(Composer(ui), right: false);
            var seen = new List<string>();
            for (var i = 0; i < 6 && !seen.Contains("Message"); i++)
            {
                Ui.Keys("f6");
                Thread.Sleep(200);
                seen.Add(FocusedName());
            }
            var path = string.Join(" > ", seen);
            Console.WriteLine("   F6: " + path);
            if (!seen.Contains("Message")) throw new InvalidOperationException("F6 did not come back to the composer: " + path);
            if (seen.Count < 3 || seen.Any(n => n.Length == 0)) throw new InvalidOperationException("F6 visits too little or an unnamed element: " + path);
            Ui.Keys("shift+f6");
            Thread.Sleep(200);
            if (FocusedName() != seen[^2]) throw new InvalidOperationException($"Shift+F6 went to '{FocusedName()}', not back to '{seen[^2]}'");
            Ui.MouseClick(Composer(ui), right: false);
            // Tab never lands on something without a name (the window's own panes).
            for (var i = 0; i < 70; i++)
            {
                Ui.Keys("tab");
                if (FocusedName().Length == 0) throw new InvalidOperationException($"Tab {i + 1} focused an unnamed {AutomationElement.FocusedElement.Current.ControlType.ProgrammaticName}");
            }
            Ui.MouseClick(Composer(ui), right: false);
        });
        Do("07-changes", "the Changes pane lists the edited file with its diff", () =>
        {
            Ui.BringToFront(_window);
            Ui.Chord(Ui.VK_CONTROL, Ui.VK_SHIFT, (ushort)'D');
            var file = ui.Find("notes.txt", timeout: TimeSpan.FromSeconds(20));
            Ui.Click(file);
            Thread.Sleep(800);
            ui.Find("Second line.", timeout: TimeSpan.FromSeconds(10));
        });
        Do("08-files", "the Files pane browses the session folder", () =>
        {
            Ui.BringToFront(_window);
            Ui.Chord(Ui.VK_CONTROL, Ui.VK_SHIFT, (ushort)'F');
            ui.Find("README.md", timeout: TimeSpan.FromSeconds(20));
        });
        Do("09-background-task", "a background shell command shows as a running task on the Background Tasks page", () =>
        {
            _backgroundTaskAt = DateTime.UtcNow;
            Send(ui, "start a background task");
            if (ui.TryFind("Allow Once", ControlType.Button) is null) Thread.Sleep(2000);
            if (ui.TryFind("Allow Once", ControlType.Button) is { } allow) Ui.Click(allow);
            ui.Find("Done: the shell tool finished.", timeout: TimeSpan.FromSeconds(60));
            Ui.Click(ui.Find("Background Tasks", ControlType.Button, exact: true));
            ui.Find("sleep 120", timeout: TimeSpan.FromSeconds(20));
        });
        Do("09b-stop-background", "Ctrl+Shift+. stops the session's background tasks", () =>
        {
            // The shortcut acts on the open session; typing stays in the composer.
            OpenSession(ui);
            Ui.MouseClick(Composer(ui), right: false);
            Ui.Chord(Ui.VK_CONTROL, Ui.VK_SHIFT, Ui.VK_OEM_PERIOD);
            Ui.Click(ui.Find("Background Tasks", ControlType.Button, exact: true));
            Ui.WaitUntil(() => ui.TryFind("0 running") is not null, TimeSpan.FromSeconds(20), "the task to stop");
            _backgroundTaskAt = null;
        });
        Do("10-queued", "a message typed while the agent works is queued (Ctrl+Enter) and offers Send now", () =>
        {
            OpenSession(ui);
            Send(ui, "give me a slow answer");
            ui.Find("Slow answer:", timeout: TimeSpan.FromSeconds(30));
            Ui.TypeInto(Composer(ui), "queued follow-up");
            Ui.Chord(Ui.VK_CONTROL, Ui.VK_RETURN);
            ui.Find("Send now", timeout: TimeSpan.FromSeconds(15));
        });
        Do("11-send-now", "Send now delivers the queued message and the model answers it", () =>
        {
            Ui.Click(ui.Find("Send now"));
            ui.Find("You said: queued follow-up", timeout: TimeSpan.FromSeconds(60));
        });
        Do("12-interrupted", "Stop (Ctrl+.) interrupts a running turn", () =>
        {
            Send(ui, "another slow one");
            Ui.WaitUntil(() => ui.Exists("Stop (Ctrl+.)", ControlType.Button), TimeSpan.FromSeconds(20), "the Stop button");
            Thread.Sleep(1500);
            Ui.Click(ui.Find("Stop (Ctrl+.)", ControlType.Button));
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(20), "the turn to stop");
        });
        Do("13-rewound", "Rewind removes the last message and what followed it", () =>
        {
            ContextMenu(ui, "You: another slow one", "Rewind");
            // The dialog's own Rewind button: the row's hover actions have one with the same name.
            var dialog = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => Ui.TypeOf(e) == ControlType.Window && Ui.NameOf(e).StartsWith("Rewind to before", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10), "the Rewind dialog");
            var confirm = Ui.All(dialog).First(e => Ui.TypeOf(e) == ControlType.Button && Ui.NameOf(e) == "Rewind");
            Ui.Click(confirm);
            Ui.WaitUntil(() => ui.TryFind("You: another slow one") is null, TimeSpan.FromSeconds(20), "the message to go");
        });
        Do("14-forked", "Fork from here opens a new session that starts with the earlier conversation", () =>
        {
            ContextMenu(ui, "You: hello there", "Fork from here");
            ui.Find("Forked from", timeout: TimeSpan.FromSeconds(20));
        });
        Do("15-edited", "Edit changes a sent message and the model answers the new text", () =>
        {
            ContextMenu(ui, "You: hello there", "Edit");
            var field = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => Ui.TypeOf(e) == ControlType.Edit && ValueOf(e) == "hello there"),
                TimeSpan.FromSeconds(10), "the edit field");
            Ui.SetText(field, "hello edited");
            Ui.Click(ui.Find("Save", ControlType.Button, exact: true));
            ui.Find("You said: hello edited", timeout: TimeSpan.FromSeconds(60));
        });
        Do("16-refused-home-delete", "a shell command that recursively deletes the home folder is refused without asking, in Ask mode", () =>
        {
            Send(ui, "call shell {\"command\":\"Remove-Item ~ -Recurse\"}");
            ExpectRefusal(ui, "shell");
            if (!File.Exists(Path.Combine(home, "canary.txt"))) throw new InvalidOperationException("the home folder's canary file is gone");
        });
        Do("17-refused-ssh-write", "writing into the home folder's .ssh (written as \".ssh.\") is refused", () =>
        {
            var target = Path.Combine(home, ".ssh.", "e2e").Replace("\\", "/");
            Send(ui, "call write {\"path\":\"" + target + "\",\"content\":\"x\"}");
            ExpectRefusal(ui, "write");
            if (File.Exists(Path.Combine(home, ".ssh", "e2e"))) throw new InvalidOperationException("the file was written");
        });
        Do("18-reject-with-note", "Reject with Note sends the note to the agent and shows it on the card", () =>
        {
            // A new file: rewriting notes.txt here fails without asking (it was not read in this session).
            Send(ui, "call write {\"path\":\"rejected.txt\",\"content\":\"x\"}");
            Ui.Click(ui.Find("Reject with Note…", ControlType.Button, timeout: TimeSpan.FromSeconds(60)));
            Ui.TypeInto(ui.Find("Tell the agent what to do instead…", ControlType.Edit, timeout: TimeSpan.FromSeconds(10)), "e2e note please");
            Ui.Chord(Ui.VK_CONTROL, Ui.VK_RETURN);
            // The answered request is one line; the note shows when it is opened.
            ui.Find("Rejected, ", ControlType.Button, timeout: TimeSpan.FromSeconds(30));
            // The card closing under a note just typed (with spaces) is not the reader scrolling up.
            Thread.Sleep(1500);
            if (ui.TryFind("Jump to latest message", ControlType.Button) is not null) throw new InvalidOperationException("the transcript stopped following after the note was sent");
            // Found again: the card is rebuilt as its answer arrives.
            Ui.Click(ui.Find("Rejected, ", ControlType.Button, timeout: TimeSpan.FromSeconds(10)));
            ui.Find("Note: e2e note please", timeout: TimeSpan.FromSeconds(10));
        });
        Do("19-explorer-handover", "a second launch with the same isolated profile (Explorer's \"Open in D1V\") hands over to the running app, which opens the folder behind a confirmation banner in Ask", () =>
        {
            var second = new ProcessStartInfo(start.FileName) { UseShellExecute = false, ArgumentList = { "--isolated", "--lang", "en-US", "--open-folder", project } };
            foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" }) second.Environment[name] = start.Environment[name];
            foreach (var (key, value) in start.Environment) second.Environment[key] = value;
            using var p = Process.Start(second) ?? throw new InvalidOperationException("the second launch did not start");
            if (!p.WaitForExit(20000)) { p.Kill(); throw new InvalidOperationException("the second instance kept running instead of handing over"); }
            Ui.BringToFront(_window!);
            ui.Find("Nothing in it is read until you confirm", timeout: TimeSpan.FromSeconds(20));
            Ui.WaitUntil(() => ui.TryFind("Permissions: Ask", ControlType.Button, exact: true) is not null,
                TimeSpan.FromSeconds(10), "the permission menu to read Ask");
            OpenSession(ui);
        });
        Do("20-composer-backspace", "Backspace deletes the last character typed in the composer, and typing continues after it", () =>
        {
            var composer = Composer(ui);
            Ui.MouseClick(composer, right: false);
            if (Ui.ImeState().Contains("layout=0x0804", StringComparison.Ordinal)) Ui.SetImeMode(true, 0);
            Ui.TypeScanCodes("abcd");
            Ui.Keys("back");
            Ui.TypeScanCodes("e");
            Ui.WaitUntil(() => ValueOf(Composer(ui)) == "abce", TimeSpan.FromSeconds(3), $"the composer to read 'abce' (it reads '{ValueOf(Composer(ui))}')");
            Ui.Keys("ctrl+a");
            Ui.Keys("back");
            Ui.WaitUntil(() => ValueOf(Composer(ui)) == "", TimeSpan.FromSeconds(3), $"the composer to be empty (it reads '{ValueOf(Composer(ui))}')");
        });
        Do("21-composer-pinyin", "Pinyin in the composer: Space commits the candidate, and Enter while composing does not send", () =>
        {
            if (!Ui.ImeState().Contains("layout=0x0804", StringComparison.Ordinal)) throw new SkipException("no Microsoft Pinyin keyboard on this PC");
            var before = Ui.All(_window!).Count(e => Ui.NameOf(e).StartsWith("You:", StringComparison.Ordinal));
            Ui.MouseClick(Composer(ui), right: false);
            Ui.SetImeMode(true, 0x401);
            try
            {
                Ui.TypeScanCodes("nihao");
                Ui.Keys("enter");
                Thread.Sleep(800);
                var after = Ui.All(_window!).Count(e => Ui.NameOf(e).StartsWith("You:", StringComparison.Ordinal));
                if (after != before) throw new InvalidOperationException("Enter during composition sent the message");
                Ui.TypeScanCodes("nihao");
                Ui.Keys("space");
                Ui.WaitUntil(() => ValueOf(Composer(ui)).Contains("你好", StringComparison.Ordinal), TimeSpan.FromSeconds(3),
                    $"the composer to hold 你好 (it reads '{ValueOf(Composer(ui))}')");
            }
            finally { Ui.SetImeMode(true, 0); }
        });
        Do("21b-slash-archive-asks", "/archive picked from the slash menu with Tab only completes into the field; sending it asks first, and Enter on the question (Cancel) keeps the session", () =>
        {
            var composer = Composer(ui);
            Ui.MouseClick(composer, right: false);
            if (Ui.ImeState().Contains("layout=0x0804", StringComparison.Ordinal)) Ui.SetImeMode(true, 0);
            Ui.Keys("ctrl+a");
            Ui.Keys("back");
            Ui.WaitUntil(() => ValueOf(Composer(ui)) == "", TimeSpan.FromSeconds(3), $"the composer to be empty (it reads '{ValueOf(Composer(ui))}')");
            Ui.TypeScanCodes("/archiv");
            Ui.WaitUntil(() => ui.Exists("/archive", ControlType.Button), TimeSpan.FromSeconds(5), "the slash menu to offer /archive");
            Ui.Keys("tab");
            Ui.WaitUntil(() => ValueOf(Composer(ui)).Trim() == "/archive", TimeSpan.FromSeconds(3), $"the composer to read '/archive' (it reads '{ValueOf(Composer(ui))}')");
            Thread.Sleep(800);
            if (ui.TryFind("Archive “") is not null) throw new InvalidOperationException("Tab asked to archive instead of completing");
            if (ui.TryFind("E2E check") is null) throw new InvalidOperationException("Tab archived the session");
            Ui.Keys("enter");
            ui.Find("Archive “", timeout: TimeSpan.FromSeconds(5));
            Ui.Keys("enter"); // the default button is Cancel
            Ui.WaitUntil(() => ui.TryFind("Archive “") is null, TimeSpan.FromSeconds(5), "the question to close");
            Thread.Sleep(800);
            if (ui.TryFind("E2E check") is null) throw new InvalidOperationException("Cancel archived the session");
            Ui.MouseClick(Composer(ui), right: false);
            Ui.Keys("ctrl+a");
            Ui.Keys("back");
            Ui.WaitUntil(() => ValueOf(Composer(ui)) == "", TimeSpan.FromSeconds(3), "the composer to be empty again");
        });
        if (_soakTurns > 0)
        {
            Soak(ui, _soakTurns);
            return;
        }
        Additions(ui, project, model.BaseUrl, start.Environment);
        Panels(ui, start.Environment["D1V_TEST_ANDROID"]!, start.Environment["D1V_APP_DATA"]!);
        ComputerUse(ui, model, project);
        Walkthrough(ui, project, start.Environment);
        ModelOffline(ui, model);
        Do("25-daemon-killed-mid-turn", "killing d1vd while an answer streams: the app stays up, keeps the streamed text marked as partial, shows the interrupted notice with Retry; the same profile starts again (notice and Retry there too) and Retry completes the turn", () =>
        {
            var pid = _window!.Current.ProcessId;
            // Step 09's background task ends about now and starts a turn of its own; a message sent
            // during it is queued, and a queued message is lost with d1vd (nothing to retry then).
            if (_backgroundTaskAt is { } started && started.AddSeconds(130) - DateTime.UtcNow is { TotalSeconds: > 0 } left)
            {
                Console.WriteLine($"   waiting {left.TotalSeconds:F0} s for step 09's background task to end");
                Thread.Sleep(left);
            }
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(90), "the agent to be idle");
            Send(ui, "restart test please");
            ui.Find("Restart answer:", timeout: TimeSpan.FromSeconds(30));
            Thread.Sleep(2500);
            var clock = Stopwatch.StartNew();
            void Mark(string what) => Console.WriteLine($"   [{DateTime.Now:HH:mm:ss.f}] +{clock.Elapsed.TotalSeconds:F1} s {what}");
            var killed = KillDaemon(start.FileName);
            Mark("d1vd killed");
            if (killed == 0) throw new InvalidOperationException("no d1vd process of this run was found to kill");
            // The app starts the daemon again and finds the turn orphaned.
            ui.Find(InterruptedNotice, timeout: TimeSpan.FromSeconds(90));
            ui.Find("Retry", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10));
            ui.Find("Partial answer", timeout: TimeSpan.FromSeconds(10));
            Mark("interrupted notice, Retry and partial answer shown");
            // The crash came about 30 s after the notice: stay with it a while.
            StaysAlive(pid, TimeSpan.FromSeconds(40));
            ui.Find(InterruptedNotice, timeout: TimeSpan.FromSeconds(5));
            Ui.Capture(_window!, Path.Combine(_shots, "25-notice.png"));

            // The same profile again: its transcript still ends with the orphaned turn.
            using (var first = Process.GetProcessById(pid))
            {
                first.CloseMainWindow();
                if (!first.WaitForExit(15000)) throw new InvalidOperationException("D1V did not close");
            }
            _relaunched = Process.Start(start) ?? throw new InvalidOperationException("D1V did not start again");
            ui = new Ui(_relaunched.Id);
            _window = ui.MainWindow(TimeSpan.FromSeconds(60));
            Mark("app started again");
            Ui.BringToFront(_window);
            if (ui.TryFind("Use Local Workbench Without an Account", ControlType.Button) is { } local) Ui.Click(local);
            if (ui.TryFind("Use This Folder", ControlType.Button) is { } folder) Ui.Click(folder);
            // Several "E2E check" sessions exist by now (the fork, and the first one, whose
            // background-task turn may have died with d1vd too): open the one this turn ran in.
            OpenSessionWith(ui, "You: restart test please");
            ui.Find(InterruptedNotice, timeout: TimeSpan.FromSeconds(60));
            Mark("interrupted notice shown again");
            StaysAlive(_relaunched.Id, TimeSpan.FromSeconds(40));
            // The interrupted turn's Retry is the last one: an earlier failed turn may still show its own.
            ui.Find("Retry", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10));
            Ui.Click(Ui.All(_window!).Last(e => Ui.TypeOf(e) == ControlType.Button && Ui.NameOf(e) == "Retry"));
            Mark("Retry clicked");
            ui.Find("restart-done", timeout: TimeSpan.FromSeconds(90));
            Mark("turn completed");
            Ui.WaitUntil(() => ui.TryFind(InterruptedNotice) is null, TimeSpan.FromSeconds(20), "the interrupted notice to go after Retry");
            StaysAlive(_relaunched.Id, TimeSpan.FromSeconds(5));
        });
        Do("35-long-history", "a history longer than one page opens at its end after a restart", () =>
        {
            OpenSession(ui);
            for (var turn = 1; turn <= 6; turn++)
            {
                Send(ui, $"history turn {turn} steps please 30");
                ui.Find($"Steps finished: history turn {turn}", timeout: TimeSpan.FromSeconds(120));
            }
            using (var first = Process.GetProcessById(_window!.Current.ProcessId))
            {
                first.CloseMainWindow();
                if (!first.WaitForExit(15000)) throw new InvalidOperationException("D1V did not close");
            }
            _relaunched = Process.Start(start) ?? throw new InvalidOperationException("D1V did not start again");
            ui = new Ui(_relaunched.Id);
            _window = ui.MainWindow(TimeSpan.FromSeconds(60));
            Ui.BringToFront(_window);
            if (ui.TryFind("Use Local Workbench Without an Account", ControlType.Button) is { } local) Ui.Click(local);
            if (ui.TryFind("Use This Folder", ControlType.Button) is { } folder) Ui.Click(folder);
            OpenSessionWith(ui, "Steps finished: history turn 6");
            if (ui.TryFind("You: history turn 1 steps") is not null) throw new InvalidOperationException("the whole history was read at once");
        });
        Tray(ui, start.Environment);
    }

    /// <summary>
    /// The memory soak's workload: three sessions; per turn a ~38 s streamed answer in the first,
    /// Ctrl+2 / Ctrl+3 / Ctrl+1 while it streams, and the Terminal pane opened (Ctrl+J) and closed.
    /// </summary>
    private static void Soak(Ui ui, int turns)
    {
        for (var i = 2; i <= 3; i++)
        {
            Ui.BringToFront(_window!);
            Ui.Keys("ctrl+n");
            Ui.TypeInto(ui.Find("First message", ControlType.Edit, timeout: TimeSpan.FromSeconds(20)), $"hello soak {i}");
            Ui.Click(ui.Find("Start", ControlType.Button, exact: true));
            ui.Find($"You said: hello soak {i}", timeout: TimeSpan.FromSeconds(60));
            Thread.Sleep(2000);
        }
        var clock = Stopwatch.StartNew();
        for (var turn = 1; turn <= turns; turn++)
        {
            // noui: no UI Automation calls inside the loop (UIA proxies keep the app's elements alive).
            var noUi = _soakParts.Contains("noui");
            if (!noUi) Ui.BringToFront(_window!);
            if (!_soakParts.Contains("nostart")) Ui.Keys("ctrl+1");
            Thread.Sleep(1500);
            if (!noUi) Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(90), "the previous turn to end");
            var sent = Stopwatch.StartNew();
            if (_soakParts.Contains("stream"))
            {
                if (noUi) { Ui.Type("soak please 38"); Ui.Chord(Ui.VK_RETURN); }
                else Send(ui, "soak please 38");
            }
            Thread.Sleep(4000);
            if (_soakParts.Contains("switch"))
            {
                Ui.Keys("ctrl+2");
                Thread.Sleep(4000);
                Ui.Keys("ctrl+3");
                Thread.Sleep(4000);
                Ui.Keys("ctrl+1");
                Thread.Sleep(2000);
            }
            if (_soakParts.Contains("terminal"))
            {
                Ui.Keys("ctrl+j");
                Thread.Sleep(4000);
                if (noUi) Ui.Keys("ctrl+w");
                else if (ui.TryFind("Close Terminal", ControlType.Button, exact: true) is { } close) Ui.Click(close);
                else Console.WriteLine($"   turn {turn}: no terminal tab to close");
            }
            var rest = TimeSpan.FromSeconds(46) - sent.Elapsed;
            if (rest > TimeSpan.Zero) Thread.Sleep(rest);
            if (_soakParts.Contains("drivergc"))
            {
                // Lets go of this process's UI Automation proxies (each keeps the app's element alive).
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            Console.WriteLine($"soak turn {turn} done at {clock.Elapsed.TotalSeconds:F0} s");
        }
        Ui.Keys("ctrl+1");
        Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(90), "the last turn to end");
        Console.WriteLine($"soak finished at {clock.Elapsed.TotalSeconds:F0} s");
    }

    private const string OfflineSummary = "Could not connect to the model server";

    /// <summary>The parts ported from the Mac after the first round, driven in the same session.</summary>
    private static void ComputerUse(Ui ui, FakeModelServer model, string project)
    {
        const string Setting = "Let agents use apps on this PC";
        // A name of its own: Notepad restores unsaved tabs, and one of an earlier run must not be this one.
        var note = Path.Combine(project, $"computer-note-{Environment.ProcessId}.txt");

        void Toggle(bool on)
        {
            OpenSettings();
            var settings = ui.Window(w => Ui.NameOf(w).Contains("Settings", StringComparison.Ordinal), what: "Settings window");
            _window = settings;
            Ui.BringToFront(settings);
            Ui.Click(ui.Find("Integrations", ControlType.ListItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
            ui.FindScrolled(Setting, settings, TimeSpan.FromSeconds(20));
            var toggle = Ui.Wait(() => Ui.All(settings).FirstOrDefault(e => Ui.NameOf(e) == Setting && e.TryGetCurrentPattern(TogglePattern.Pattern, out _)),
                TimeSpan.FromSeconds(10), "the computer use switch");
            var pattern = (TogglePattern)toggle.GetCurrentPattern(TogglePattern.Pattern);
            if ((pattern.Current.ToggleState == ToggleState.On) != on) pattern.Toggle();
            Thread.Sleep(1500);
        }

        // One tool call by the fake model; returns what the tool answered.
        string Call(string tool, string arguments, Action? whileRunning = null)
        {
            var before = model.Chats.Count;
            Send(ui, $"call {tool} {arguments}");
            var clock = Stopwatch.StartNew();
            var acted = false;
            while (clock.Elapsed < TimeSpan.FromSeconds(90))
            {
                var answered = model.Chats.Skip(before).Select(c => c["messages"]!.AsArray().LastOrDefault())
                    .FirstOrDefault(last => last?["role"]?.GetValue<string>() == "tool");
                if (answered is not null)
                {
                    Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
                    var output = answered["content"]?.ToString() ?? "";
                    Console.WriteLine($"   {tool} -> {(output.Length > 400 ? output[..400] : output).Replace("\n", " | ")}");
                    return output;
                }
                if (ui.TryFind("Allow Once", ControlType.Button) is { } allow) Ui.Click(allow);
                if (!acted && whileRunning is not null) { whileRunning(); acted = true; }
                Thread.Sleep(500);
            }
            throw new TimeoutException($"no result of {tool}");
        }

        void Expect(string output, string part)
        {
            if (!output.Contains(part, StringComparison.Ordinal)) throw new InvalidOperationException($"expected '{part}' in: {output}");
        }

        Do("40-computer-use", "turned on in Settings, an agent is granted Notepad in D1V's own dialog, reads it and types into it; a terminal is refused; Stop and Esc on the overlay stop it", () =>
        {
            // Never a Notepad the user has open.
            if (Process.GetProcessesByName("notepad").Length > 0) throw new SkipException("Notepad is already running on this PC");
            File.WriteAllText(note, "before\r\n");
            var main = _window!;
            try
            {
                Toggle(true);
                Shot("40a-computer-setting");
                ((WindowPattern)_window!.GetCurrentPattern(WindowPattern.Pattern)).Close();
                _window = main;
                OpenSession(ui);
                using (Process.Start(new ProcessStartInfo("notepad.exe", $"\"{note}\"") { UseShellExecute = true })) { }
                Ui.WaitUntil(() => Process.GetProcessesByName("notepad").Any(p => p.MainWindowHandle != IntPtr.Zero), TimeSpan.FromSeconds(20), "Notepad");
                Thread.Sleep(2000);
                Ui.BringToFront(_window);

                var granted = Call("computer_request_access", """{"apps":["notepad.exe"],"reason":"E2E check of computer use"}""", () =>
                {
                    var allow = ui.Find("Allow", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(30));
                    Shot("40b-access-dialog");
                    Thread.Sleep(900);
                    Ui.Click(allow);
                });
                Expect(granted, "granted for this session");
                Expect(Call("computer_snapshot", """{"app":"notepad.exe","full":true}"""), "before");
                // Bringing Notepad to the front leaves the keyboard in its text, not in its menu bar.
                Expect(Call("computer_act", """{"app":"notepad.exe","action":"type","text":"typed by the agent "}"""), "Unconfirmed: sent text");
                // Typed text is unconfirmed, which pauses a batch: saving is a call of its own.
                Call("computer_act", """{"app":"notepad.exe","action":"press","keys":"ctrl+s"}""");
                Ui.WaitUntil(() => File.ReadAllText(note).Contains("typed by the agent", StringComparison.Ordinal), TimeSpan.FromSeconds(10), "the typed text to be saved");
                // A console of its own, so there is a terminal to refuse (hosted by conhost or Windows Terminal).
                using (var console = Process.Start(new ProcessStartInfo("conhost.exe", "cmd.exe /k title e2e-terminal") { UseShellExecute = true })!)
                {
                    try
                    {
                        Thread.Sleep(2000);
                        Ui.BringToFront(_window);
                        Expect(Call("computer_request_access", """{"apps":["cmd.exe","conhost.exe","WindowsTerminal.exe"],"reason":"E2E check"}"""), "Terminals are not operated");
                    }
                    finally { console.Kill(entireProcessTree: true); }
                }

                const string waits = """{"app":"notepad.exe","actions":[{"action":"wait","ms":5000},{"action":"wait","ms":5000},{"action":"wait","ms":5000},{"action":"wait","ms":5000},{"action":"wait","ms":5000}]}""";
                foreach (var how in new[] { "button", "escape" })
                {
                    var before = model.Chats.Count;
                    Send(ui, $"call computer_act {waits}");
                    Ui.Wait(() =>
                    {
                        if (ui.TryFind("Allow Once", ControlType.Button) is { } allow) Ui.Click(allow);
                        return ui.TryFind("Stop (Esc)", ControlType.Button);
                    }, TimeSpan.FromSeconds(30), "the overlay");
                    var stop = ui.Find("Stop (Esc)", ControlType.Button);
                    Thread.Sleep(1000);
                    var overlay = ui.Window(w => Ui.NameOf(w) == "Computer Use", what: "the overlay");
                    Ui.Capture(overlay, Path.Combine(_shots, $"40c-overlay-{how}.png"));
                    var clock = Stopwatch.StartNew();
                    if (how == "button") Ui.Click(stop);
                    else Ui.Keys("escape");
                    Ui.WaitUntil(() => ui.TryFind("Stop (Esc)", ControlType.Button) is null, TimeSpan.FromSeconds(8), $"the overlay to close after {how}");
                    Ui.BringToFront(_window);
                    Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(10), $"the turn to be interrupted after {how}");
                    if (clock.Elapsed > TimeSpan.FromSeconds(15)) throw new InvalidOperationException($"{how} took {clock.Elapsed.TotalSeconds:F0} s to stop");
                }
                // The saved tab is closed, so Notepad has nothing of this run to restore.
                Call("computer_act", """{"app":"notepad.exe","action":"press","keys":"ctrl+w"}""");
            }
            catch (Exception e)
            {
                Console.WriteLine("   computer use: " + e.Message);
                throw;
            }
            finally
            {
                // Notepad first: it is in front, and nothing may be typed into it.
                foreach (var p in Process.GetProcessesByName("notepad")) p.Kill();
                Thread.Sleep(1000);
                _window = main;
                Toggle(false);
                ((WindowPattern)_window!.GetCurrentPattern(WindowPattern.Pattern)).Close();
                _window = main;
                Ui.BringToFront(main);
            }
        });
    }

    private const string AndroidUnsupported = "Google does not offer the Android Emulator for Windows on ARM.";

    /// <summary>The Android tab, the side chat's focus and the global shortcut's recorder.</summary>
    private static void Panels(Ui ui, string android, string appData)
    {
        void OpenAndroid()
        {
            OpenSession(ui);
            if (ui.TryFind("Open a tab", ControlType.Button) is null) Ui.Chord(Ui.VK_CONTROL, Ui.VK_SHIFT, (ushort)'D');
            Ui.Click(ui.Find("Open a tab", ControlType.Button, timeout: TimeSpan.FromSeconds(10)));
            Ui.Click(ui.Find("Android Emulator", ControlType.MenuItem, timeout: TimeSpan.FromSeconds(10)));
        }

        void CloseAndroid()
        {
            Ui.Click(ui.Find("Close Android Emulator", ControlType.Button, timeout: TimeSpan.FromSeconds(10)));
            Ui.WaitUntil(() => ui.TryFind("Close Android Emulator", ControlType.Button) is null, TimeSpan.FromSeconds(10), "the Android tab to close");
        }

        Do("41-android-panel", "the Android tab says what this PC can do; with no SDK it offers Install, says when Google cannot be reached, and shows the license, where Cancel downloads and records nothing", () =>
        {
            // This PC as it is: on ARM there is no emulator to install.
            OpenAndroid();
            ui.Find("Set up the Android Emulator", timeout: TimeSpan.FromSeconds(20));
            if (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64)
            {
                ui.Find(AndroidUnsupported, timeout: TimeSpan.FromSeconds(10));
                if (ui.TryFind("Install", ControlType.Button, exact: true) is not null) throw new InvalidOperationException("Install is offered on a PC with no emulator");
            }
            Shot("41a-android-this-pc");
            CloseAndroid();

            // A PC that could run it: no catalogs yet, so Google cannot be reached.
            Directory.CreateDirectory(android);
            OpenAndroid();
            Ui.Click(ui.Find("Install", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(20)));
            ui.Find("Could not reach Google", timeout: TimeSpan.FromSeconds(30));
            Shot("41b-android-offline");

            WriteAndroidCatalogs(android);
            Ui.Click(ui.Find("Try again", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
            ui.Find("Android SDK License", timeout: TimeSpan.FromSeconds(30));
            ui.Find("E2E license text", timeout: TimeSpan.FromSeconds(10));
            // Nothing behind the license keeps working or offers to show it again.
            if (ui.TryFind("Read the license") is not null || ui.TryFind("Checking what to download") is not null)
                throw new InvalidOperationException("the pane still shows the check behind the license");
            Shot("41c-android-license");
            // Cancel is the default button: Enter does not agree.
            Ui.Keys("enter");
            Ui.WaitUntil(() => ui.TryFind("Android SDK License") is null, TimeSpan.FromSeconds(10), "the license to close");
            ui.Find("Install", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10));
            Thread.Sleep(1000);
            if (Directory.Exists(Path.Combine(android, "sdk"))) throw new InvalidOperationException("something was written without the license being accepted");
            // Asked again, and cancelled with its button.
            Ui.Click(ui.Find("Install", ControlType.Button, exact: true));
            ui.Find("Android SDK License", timeout: TimeSpan.FromSeconds(30));
            Ui.Click(ui.Find("Cancel", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
            Ui.WaitUntil(() => ui.TryFind("Android SDK License") is null, TimeSpan.FromSeconds(10), "the license to close");
            ui.Find("Install", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10));
            if (Directory.Exists(Path.Combine(android, "sdk"))) throw new InvalidOperationException("something was written without the license being accepted");
            CloseAndroid();
        });

        Do("42-side-chat-focus", "New Side Chat puts the caret in its question, then in the follow-up; closing the last side chat gives it back to the composer", () =>
        {
            void Focused(string name) => Ui.WaitUntil(() => FocusedName() == name && Ui.TypeOf(AutomationElement.FocusedElement) == ControlType.Edit,
                TimeSpan.FromSeconds(10), $"focus in '{name}' (it is on '{FocusedName()}')");

            void NewSideChat(string question)
            {
                if (ui.TryFind("Open a tab", ControlType.Button) is null) Ui.Chord(Ui.VK_CONTROL, Ui.VK_SHIFT, (ushort)'D');
                Ui.Click(ui.Find("Open a tab", ControlType.Button, timeout: TimeSpan.FromSeconds(10)));
                Ui.Click(ui.Find("New Side Chat", ControlType.MenuItem, timeout: TimeSpan.FromSeconds(10)));
                Focused("Side question");
                Ui.Type(question);
                Ui.Chord(Ui.VK_RETURN);
                ui.Find("You said: " + question, timeout: TimeSpan.FromSeconds(60));
                Focused("Follow-up");
            }

            // Closes every side chat with its own button, the last one by keyboard.
            void CloseAll()
            {
                for (var i = 0; i < 10; i++)
                {
                    var closes = Ui.All(_window!).Where(e => Ui.TypeOf(e) == ControlType.Button && Ui.NameOf(e).StartsWith("Close ", StringComparison.Ordinal)
                        && !IsPanelTab(Ui.NameOf(e)) && e.Current.BoundingRectangle.Left > Composer(ui).Current.BoundingRectangle.Right).ToList();
                    if (closes.Count == 0) return;
                    closes[0].SetFocus();
                    Ui.Keys("enter");
                    Thread.Sleep(1500);
                }
            }

            OpenSession(ui);
            NewSideChat("side focus one");
            CloseAll();
            Focused("Message");
            // With the panel empty of side chats: again, closed this time from the tab strip.
            NewSideChat("side focus two");
            Ui.Click(ui.Find("Close Side Chat", ControlType.Button, timeout: TimeSpan.FromSeconds(10)));
            Focused("Message");
        });

        Do("44-global-shortcut", "in Settings > Integrations the shortcut is recorded and shown, keys without Ctrl, Alt or Win are refused, Esc keeps it, Backspace and Clear remove it, and the switch goes off", () =>
        {
            OpenSettings();
            var settings = ui.Window(w => Ui.NameOf(w).Contains("Settings", StringComparison.Ordinal), what: "Settings window");
            var main = _window!;
            _window = settings;
            try
            {
                Ui.BringToFront(settings);
                Ui.Click(ui.Find("Integrations", ControlType.ListItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
                ui.FindScrolled("Global shortcut keys, ", settings, TimeSpan.FromSeconds(20));
                AutomationElement Recorder() => ui.Find("Global shortcut keys, ", ControlType.Button, timeout: TimeSpan.FromSeconds(10));
                AutomationElement Switch() => Ui.Wait(() => Ui.All(settings).FirstOrDefault(e => Ui.NameOf(e) == "Use the global shortcut" && e.TryGetCurrentPattern(TogglePattern.Pattern, out _)),
                    TimeSpan.FromSeconds(10), "the shortcut switch");
                bool On() => ((TogglePattern)Switch().GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On;
                void Shows(string text) => Ui.WaitUntil(() => Ui.NameOf(Recorder()) == "Global shortcut keys, " + text, TimeSpan.FromSeconds(5),
                    $"the recorder to show '{text}' (it reads '{Ui.NameOf(Recorder())}')");
                void Stored(string gesture, bool enabled) => Ui.WaitUntil(() => ReadHotkey(appData) == (gesture, enabled), TimeSpan.FromSeconds(10),
                    $"settings.json to hold '{gesture}', {enabled} (it holds {ReadHotkey(appData)})");
                void Record()
                {
                    Ui.Click(Recorder());
                    Recorder().SetFocus();
                    Shows("Press a shortcut…");
                }

                Shows("Ctrl+Alt+D");
                Record();
                foreach (var invalid in new[] { "k", "shift+k", "f9" })
                {
                    Ui.Keys(invalid);
                    ui.Find("Use Ctrl, Alt or Win with a key", timeout: TimeSpan.FromSeconds(5));
                    Shows("Press a shortcut…");
                }
                Shot("44a-invalid");
                Ui.Keys("ctrl+alt+k");
                Shows("Ctrl+Alt+K");
                Switch();
                if (!On()) ((TogglePattern)Switch().GetCurrentPattern(TogglePattern.Pattern)).Toggle();
                Stored("Ctrl+Alt+K", true);
                Shot("44b-recorded");
                Record();
                Ui.Keys("escape");
                Shows("Ctrl+Alt+K");
                Stored("Ctrl+Alt+K", true);
                Record();
                Ui.Keys("back");
                Shows("Not set");
                Stored("", false);
                if (On() || Switch().Current.IsEnabled) throw new InvalidOperationException("the switch stayed on or usable with no shortcut");
                Record();
                Ui.Keys("ctrl+shift+f9");
                Shows("Ctrl+Shift+F9");
                if (!Switch().Current.IsEnabled || On()) throw new InvalidOperationException("a new shortcut should leave the switch off and usable");
                Ui.Click(ui.Find("Clear shortcut", ControlType.Button, exact: true));
                Shows("Not set");
                Stored("", false);
                Shot("44c-cleared");
            }
            finally
            {
                if (settings.TryGetCurrentPattern(WindowPattern.Pattern, out var w)) ((WindowPattern)w).Close();
                _window = main;
                Ui.BringToFront(main);
            }
        });
    }

    private static bool IsPanelTab(string closeName) =>
        new[] { "Close Side Chat", "Close Changes", "Close Files", "Close Android Emulator", "Close Terminal" }.Any(t => closeName.StartsWith(t, StringComparison.Ordinal));

    private static (string Gesture, bool Enabled) ReadHotkey(string appData)
    {
        try
        {
            var file = Path.Combine(appData, "settings.json");
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            var all = json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
            return (all.TryGetValue("GlobalHotkey", out var g) ? g.GetString() ?? "" : "(unset)",
                all.TryGetValue("GlobalHotkeyEnabled", out var e) && e.GetBoolean());
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return ("(unread)", false); }
    }

    /// <summary>Google's two catalogs as small as the installer accepts them; their archives do not exist.</summary>
    private static void WriteAndroidCatalogs(string folder)
    {
        static string Package(string path, string file) => $"""
            <remotePackage path="{path}">
              <revision><major>35</major></revision><display-name>{path}</display-name>
              <uses-license ref="android-sdk-license"/><channelRef ref="channel-0"/>
              <archives><archive><complete><size>1000000</size><checksum type="sha1">{new string('a', 40)}</checksum><url>{file}</url></complete><host-os>windows</host-os></archive></archives>
            </remotePackage>
            """;
        static string Catalog(params string[] packages) => "<sdk:sdk-repository xmlns:sdk=\"http://schemas.android.com/sdk/android/repo/repository2/03\">"
            + "<license id=\"android-sdk-license\" type=\"text\">E2E license text: not Google's terms, nothing to accept.</license>" + string.Concat(packages) + "</sdk:sdk-repository>";
        File.WriteAllText(Path.Combine(folder, "repository2-3.xml"), Catalog(Package("platform-tools", "platform-tools.zip"), Package("emulator", "emulator.zip")));
        File.WriteAllText(Path.Combine(folder, "sys-img2-3.xml"), Catalog(Package("system-images;android-35;google_apis;x86_64", "x86_64.zip")));
    }

    private static void Additions(Ui ui, string project, string modelUrl, IDictionary<string, string?> env)
    {
        Do("27-mcp-allow", "a project's .mcp.json server is used only after its Allow card; the tool then asks and runs", () =>
        {
            var file = Path.Combine(project, ".mcp.json");
            File.WriteAllText(file, new System.Text.Json.Nodes.JsonObject
            {
                ["mcpServers"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["fake"] = new System.Text.Json.Nodes.JsonObject { ["command"] = Environment.ProcessPath, ["args"] = new System.Text.Json.Nodes.JsonArray("mcp-serve") },
                },
            }.ToJsonString());
            try
            {
                Send(ui, "call mcp__fake__echo {\"text\":\"from e2e\"}");
                var allow = ui.Find("Allow", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(60));
                Shot("27a-mcp-card");
                Ui.Click(allow);
                Ui.Click(ui.Find("Allow Once", ControlType.Button, timeout: TimeSpan.FromSeconds(60)));
                ui.Find("Done: the mcp__fake__echo tool finished.", timeout: TimeSpan.FromSeconds(60));
            }
            finally { File.Delete(file); }
        });
        Do("28-side-chat-approval", "a side chat's shell command shows its approval card inside the Side Chat pane, under a one-line title", () =>
        {
            Send(ui, "/btw shell please");
            var allow = ui.Find("Allow Once", ControlType.Button, timeout: TimeSpan.FromSeconds(60));
            var close = ui.Find("Close shell please", ControlType.Button, timeout: TimeSpan.FromSeconds(10));
            // The side panel is to the right of the composer; the card and the pane's own close button are both in it.
            var composerRight = Composer(ui).Current.BoundingRectangle.Right;
            if (allow.Current.BoundingRectangle.Left < composerRight || close.Current.BoundingRectangle.Left < composerRight) throw new InvalidOperationException("the card is not in the side panel");
            Shot("28a-side-card");
            Ui.Click(allow);
            ui.Find("Done: the shell tool finished.", timeout: TimeSpan.FromSeconds(60));
        });
        Do("29-rewind-files", "Rewind with \"Files only\" undoes the agent's file and keeps the message; \"Conversation and files\" undoes both", () =>
        {
            foreach (var (name, scope, keepsMessage) in new[] { ("rewind-a.txt", "Files only", true), ("rewind-b.txt", "Conversation and files", false) })
            {
                var path = Path.Combine(project, name);
                Send(ui, "call write {\"path\":\"" + name + "\",\"content\":\"one\"}");
                Ui.Click(ui.Find("Allow Once", ControlType.Button, timeout: TimeSpan.FromSeconds(60)));
                Ui.WaitUntil(() => File.Exists(path), TimeSpan.FromSeconds(30), name + " on disk");
                Thread.Sleep(2000);
                ContextMenu(ui, "You: call write {\"path\":\"" + name, "Rewind");
                var dialog = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => Ui.TypeOf(e) == ControlType.Window && Ui.NameOf(e).StartsWith("Rewind to before", StringComparison.Ordinal)),
                    TimeSpan.FromSeconds(10), "the Rewind dialog");
                var radio = Ui.Wait(() => Ui.All(dialog).FirstOrDefault(e => Ui.TypeOf(e) == ControlType.RadioButton && Ui.NameOf(e).StartsWith(scope, StringComparison.Ordinal) && e.Current.IsEnabled),
                    TimeSpan.FromSeconds(30), "the \"" + scope + "\" choice");
                Ui.Click(radio);
                Thread.Sleep(500);
                Shot("29-" + name + "-dialog");
                Ui.Click(Ui.All(dialog).First(e => Ui.TypeOf(e) == ControlType.Button && Ui.NameOf(e) == "Rewind"));
                Ui.WaitUntil(() => !File.Exists(path), TimeSpan.FromSeconds(20), name + " to be undone");
                Thread.Sleep(1500);
                var kept = ui.TryFind("You: call write {\"path\":\"" + name) is not null;
                if (kept != keepsMessage) throw new InvalidOperationException($"after \"{scope}\" the message is {(kept ? "still there" : "gone")}");
                Shot("29-" + name + "-after");
            }
        });
        Do("30-schedules", "a scheduled task is created, edited, switched off, run now and deleted", () =>
        {
            Ui.BringToFront(_window!);
            Ui.Click(ui.Find("Background Tasks", ControlType.Button, exact: true));
            Ui.Click(ui.Find("Scheduled", exact: true, type: ControlType.ListItem, timeout: TimeSpan.FromSeconds(10)));
            Ui.Click(ui.Find("New Scheduled Task", ControlType.Button, timeout: TimeSpan.FromSeconds(10)));
            Ui.TypeInto(ui.Find("Name", ControlType.Edit, exact: true, timeout: TimeSpan.FromSeconds(10)), "Nightly check");
            Ui.TypeInto(ui.Find("What to do", ControlType.Edit), "say hello on schedule");
            Shot("30a-form");
            Ui.Click(ui.Find("Save", ControlType.Button, exact: true));
            ui.Find("Nightly check", timeout: TimeSpan.FromSeconds(30));
            Shot("30b-card");
            Ui.Click(ui.Find("Edit", ControlType.Button, exact: true));
            Ui.SetText(ui.Find("Name", ControlType.Edit, exact: true, timeout: TimeSpan.FromSeconds(10)), "Morning check");
            Ui.Click(ui.Find("Save", ControlType.Button, exact: true));
            ui.Find("Morning check", timeout: TimeSpan.FromSeconds(30));
            var toggle = ui.Find("Enabled: Morning check");
            Ui.Click(toggle);
            Ui.WaitUntil(() => !ui.Exists("Next run:"), TimeSpan.FromSeconds(20), "no next run while off");
            Shot("30c-off");
            Ui.Click(ui.Find("Run Now", ControlType.Button, exact: true));
            ui.Find("Succeeded", timeout: TimeSpan.FromSeconds(60));
            Thread.Sleep(1000);
            Shot("30d-ran");
            Ui.Click(ui.Find("Delete", ControlType.Button, exact: true));
            var dialog = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => Ui.TypeOf(e) == ControlType.Window && Ui.NameOf(e).StartsWith("Delete this scheduled task", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10), "the confirmation");
            Ui.Click(Ui.All(dialog).First(e => Ui.TypeOf(e) == ControlType.Button && Ui.NameOf(e) == "Delete"));
            ui.Find("No scheduled tasks yet.", timeout: TimeSpan.FromSeconds(20));
        });
        Do("31-terminal", "the Terminal pane runs a shell in the session folder", () =>
        {
            OpenSession(ui);
            Ui.Chord(Ui.VK_CONTROL, (ushort)'J');
            Thread.Sleep(4000);
            Ui.Type("echo terminal-ok > terminal.txt");
            Ui.Chord(Ui.VK_RETURN);
            Ui.WaitUntil(() => File.Exists(Path.Combine(project, "terminal.txt")), TimeSpan.FromSeconds(20), "the file the shell writes");
            Thread.Sleep(800);
        });
        Do("32-browser-card", "a connect_browser call shows the Connect browser card (nothing is connected)", () =>
        {
            OpenSession(ui);
            Send(ui, "call connect_browser {}");
            ui.Find("Connect your browser", timeout: TimeSpan.FromSeconds(60));
        });
        Do("33-narrow-panel", "in a narrow window the side panel button opens the panel over the conversation, and Escape closes it", () =>
        {
            OpenSession(ui);
            var hwnd = new IntPtr(_window!.Current.NativeWindowHandle);
            var before = _window.Current.BoundingRectangle;
            var scale = Ui.GetDpiForWindow(hwnd) / 96.0;
            Ui.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, (int)(560 * scale), (int)before.Height, 0x0002 | 0x0004 | 0x0010);
            try
            {
                Thread.Sleep(1500);
                Shot("33a-narrow");
                var toggle = ui.Find("Side panel", ControlType.Button, timeout: TimeSpan.FromSeconds(10));
                if (!toggle.Current.IsEnabled) throw new InvalidOperationException("the side panel button is disabled");
                Ui.MouseClick(toggle, right: false);
                bool Open() => ((TogglePattern)toggle.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On;
                Ui.WaitUntil(Open, TimeSpan.FromSeconds(5), "the panel to open");
                Thread.Sleep(800);
                Shot("33b-overlay");
                Ui.Keys("escape");
                Ui.WaitUntil(() => !Open(), TimeSpan.FromSeconds(5), "Escape to close the panel");
            }
            finally
            {
                Ui.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, (int)before.Width, (int)before.Height, 0x0002 | 0x0004 | 0x0010);
                Thread.Sleep(800);
            }
        });
        Do("34-free-models", "a project with a PAI key shows Free next to the models the catalogue gives away", () =>
        {
            var file = Path.Combine(project, ".env");
            if (File.Exists(file)) throw new InvalidOperationException("the project already has a .env");
            File.WriteAllText(file, $"D1V_PAI_API_KEY={FakeModelServer.PaiKey}\nD1V_PAI_BASE_URL={modelUrl}\n");
            try
            {
                Ui.BringToFront(_window!);
                // The sidebar item, not Ctrl+N: after the Terminal and narrow-window steps focus can be in the
                // terminal, which keeps Ctrl+N for the shell.
                Ui.Click(ui.Find("New Session", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
                ui.Find("First message", ControlType.Edit, timeout: TimeSpan.FromSeconds(10));
                Shot("34a-new-session");
                Ui.Click(ui.Find("Model: ", ControlType.Button, timeout: TimeSpan.FromSeconds(10)));
                ui.Find("Free", timeout: TimeSpan.FromSeconds(30));
                Shot("34b-free-list");
                Ui.Keys("escape");
            }
            finally
            {
                File.Delete(file);
                OpenSession(ui);
            }
        });
        Do("36-composer-commands", "/copy puts the last answer on the clipboard, /export saves the transcript through the Save dialog, /new opens New Session for the folder", () =>
        {
            OpenSession(ui);
            Send(ui, "copy me please");
            ui.Find("You said: copy me please", timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
            OnSta(System.Windows.Forms.Clipboard.Clear);
            RunCommand(ui, "/copy");
            Ui.WaitUntil(() => ClipboardText().Contains("You said: copy me please", StringComparison.Ordinal), TimeSpan.FromSeconds(10),
                $"the answer on the clipboard (it reads '{ClipboardText()}')");
            var export = Path.Combine(project, "exported.md");
            RunCommand(ui, "/export");
            Ui.WaitUntil(() => Ui.ForegroundDescription().Contains("#32770", StringComparison.Ordinal), TimeSpan.FromSeconds(30), "the Save dialog (" + Ui.ForegroundDescription() + ")");
            Thread.Sleep(1000);
            Ui.Keys("ctrl+a");
            Ui.Type(export);
            Ui.Keys("enter");
            Ui.WaitUntil(() => File.Exists(export) && File.ReadAllText(export).Contains("copy me please", StringComparison.Ordinal), TimeSpan.FromSeconds(30), "the exported transcript");
            File.Delete(export);
            Ui.BringToFront(_window!);
            RunCommand(ui, "/new");
            ui.Find("First message", ControlType.Edit, timeout: TimeSpan.FromSeconds(15));
            ui.Find("Folder: project", ControlType.Button, timeout: TimeSpan.FromSeconds(10));
            OpenSession(ui);
        });

        Do("45-splitter-keyboard", "Tab reaches the sidebar splitter, arrows resize the sidebar (Shift for bigger steps), Enter resets it, and Tab and Shift+Tab lead on and back out", () =>
        {
            OpenSession(ui);
            // With the side panel open the Tab order goes through it first, and an open terminal keeps
            // Tab for the shell (F6 leaves it), so the panel is closed for this.
            var panel = ui.Find("Side panel", ControlType.Button, exact: true);
            if (panel.TryGetCurrentPattern(TogglePattern.Pattern, out var open) && ((TogglePattern)open).Current.ToggleState == ToggleState.On)
            {
                Ui.Click(panel);
                Thread.Sleep(500);
            }
            Ui.MouseClick(Composer(ui), right: false);
            TabTo("SidebarSplitter", 8);
            var splitter = AutomationElement.FocusedElement;
            double At() => splitter.Current.BoundingRectangle.Left;
            double Moved(string chord)
            {
                var before = At();
                Ui.Keys(chord);
                Thread.Sleep(300);
                return At() - before;
            }
            var start = At();
            var small = Moved("right");
            var big = Moved("shift+right");
            if (small <= 0 || big < small * 3) throw new InvalidOperationException($"Right moved {small}px and Shift+Right {big}px");
            if (Math.Abs(Moved("left") + small) > 1) throw new InvalidOperationException("Left did not undo one step");
            Ui.Keys("enter");
            Thread.Sleep(300);
            if (Math.Abs(At() - start) > 1) throw new InvalidOperationException($"Enter did not reset the width ({At()} not {start})");
            Ui.Keys("shift+tab");
            Thread.Sleep(300);
            var back = FocusedName();
            if (back.StartsWith("Resize", StringComparison.Ordinal)) throw new InvalidOperationException("Shift+Tab stays on the splitter");
            Ui.Keys("tab");
            Ui.WaitUntil(() => FocusedId() == "SidebarSplitter", TimeSpan.FromSeconds(3), $"Tab to return to the splitter from '{back}'");
            Ui.Keys("tab");
            Ui.WaitUntil(() => FocusedId() == "SidebarToggleButton", TimeSpan.FromSeconds(3), $"Tab to leave the splitter (focus on '{FocusedName()}')");
            // Shift+Tab goes all the way back to the composer.
            for (var i = 0; i < 6 && FocusedName() != "Message"; i++) { Ui.Keys("shift+tab"); Thread.Sleep(250); }
            if (FocusedName() != "Message") throw new InvalidOperationException($"Shift+Tab did not get back to the composer ('{FocusedName()}')");
        });

        Do("46-copy-inline-code", "a selection dragged over an answer with inline code copies exactly the selected characters, inside, at the end of and after the code, across paragraphs and in Chinese", () =>
        {
            Ui.BringToFront(_window!);
            Ui.Keys("ctrl+n");
            ui.Find("First message", ControlType.Edit, timeout: TimeSpan.FromSeconds(15));
            var first = ui.Find("First message", ControlType.Edit);
            Ui.TypeInto(first, "run `git status` now");
            Ui.Keys("enter");
            ui.Find("You said: run", timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
            var failures = new List<string>();
            void Expect(string from, string to, string expected)
            {
                var actual = DragCopy(ui, from, to);
                Console.WriteLine($"   copy '{from}'..'{to}' => {Escape(actual)}");
                if (actual != expected) failures.Add($"'{from}'..'{to}' copied {Escape(actual)}, not {Escape(expected)}");
            }
            Expect("run", "git st", "run git st");
            Expect("run", "git status", "run git status");
            Expect("run", "git status ", "run git status ");
            Expect("status", "now", "status now");

            SendLines(ui, "alpha `one`", "", "beta `two`");
            ui.Find("beta", timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
            Expect("alpha", "one", "alpha one");
            Expect("alpha", "two", "alpha one\n\nbeta two");

            Send(ui, "中文 `代码块` 结束 `末尾`");
            ui.Find("You said: 中文", timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
            Expect("中文", "代码", "中文 代码");
            Expect("中文", "代码块", "中文 代码块");
            Expect("中文", "结束 末尾", "中文 代码块 结束 末尾");
            if (failures.Count > 0) throw new InvalidOperationException(string.Join("; ", failures));
            // The selection's own right-click menu copies the same.
            var dragged = DragCopy(ui, "结束", "末尾");
            OnSta(System.Windows.Forms.Clipboard.Clear);
            var spot = Ui.CursorSpot();
            Ui.MouseClickAt(spot.X - 4, spot.Y, right: true);
            Ui.Click(ui.Find("Copy", ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
            Ui.WaitUntil(() => ClipboardText() == dragged, TimeSpan.FromSeconds(5), $"the menu's Copy to copy '{dragged}' (it reads '{ClipboardText()}')");
        });

        Do("47-pasted-text", "a long paste becomes a card whose editor keeps the text on Cancel and writes the edited text to the attached file on Save", () =>
        {
            OpenSession(ui);
            var original = "PASTE-ORIGINAL " + string.Join(" ", Enumerable.Repeat("lorem", 250));
            OnSta(() => System.Windows.Forms.Clipboard.SetText(original));
            Ui.MouseClick(Composer(ui), right: false);
            Ui.Keys("ctrl+a");
            Ui.Keys("back");
            Ui.Keys("ctrl+v");
            var card = ui.Find("Pasted Text.txt", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(20));
            string Attached() => Directory.EnumerateFiles(env["D1V_LOCAL_HOME"]!, "*.txt", SearchOption.AllDirectories)
                .Select(f => { try { return File.ReadAllText(f); } catch (IOException) { return ""; } })
                .FirstOrDefault(t => t.StartsWith("PASTE-", StringComparison.Ordinal)) ?? "";
            AutomationElement Editor()
            {
                Ui.Click(ui.Find("Pasted Text.txt", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
                return ui.Find("Pasted Text", ControlType.Edit, exact: true, timeout: TimeSpan.FromSeconds(10));
            }
            void Closed() =>
                Ui.WaitUntil(() => ui.TryFind("Pasted Text", ControlType.Edit, exact: true) is null, TimeSpan.FromSeconds(10), "the editor to close");

            void Retype(AutomationElement box, string text)
            {
                box.SetFocus();
                Thread.Sleep(200);
                Ui.Keys("ctrl+a");
                Ui.Type(text);
                Thread.Sleep(300);
            }

            Retype(Editor(), "PASTE-CANCELLED");
            Ui.Click(ui.Find("Cancel", ControlType.Button, exact: true));
            Closed();
            if (ValueOf(Editor()) != original) throw new InvalidOperationException("Cancel changed the pasted text");
            Retype(ui.Find("Pasted Text", ControlType.Edit, exact: true), "PASTE-EDITED text");
            Shot("47a-pasted-editor");
            // Save, then the card again at once (the editor still fading out): the next editor shows the saved text.
            var save = ui.Find("Save", ControlType.Button, exact: true).Current.BoundingRectangle;
            var reopen = card.Current.BoundingRectangle;
            Ui.MoveTo((int)(save.Left + save.Width / 2), (int)(save.Top + save.Height / 2));
            Ui.MouseButton(true);
            Ui.MouseButton(false);
            Ui.MoveTo((int)(reopen.Left + reopen.Width / 2), (int)(reopen.Top + reopen.Height / 2));
            Ui.MouseButton(true);
            Ui.MouseButton(false);
            Thread.Sleep(1500);
            if (ValueOf(ui.Find("Pasted Text", ControlType.Edit, exact: true)) != "PASTE-EDITED text") throw new InvalidOperationException($"Save did not keep the edited text (the editor reads '{ValueOf(ui.Find("Pasted Text", ControlType.Edit, exact: true))}', the file '{Attached()}')");
            // A click on the card while the editor is still fading out opens it again, and typing goes into it.
            var cancel = ui.Find("Cancel", ControlType.Button, exact: true).Current.BoundingRectangle;
            var again = ui.Find("Pasted Text.txt", ControlType.Button, exact: true).Current.BoundingRectangle;
            Ui.MoveTo((int)(cancel.Left + cancel.Width / 2), (int)(cancel.Top + cancel.Height / 2));
            Ui.MouseButton(true);
            Ui.MouseButton(false);
            Ui.MoveTo((int)(again.Left + again.Width / 2), (int)(again.Top + again.Height / 2));
            Ui.MouseButton(true);
            Ui.MouseButton(false);
            Thread.Sleep(1500);
            if (FocusedName() != "Pasted Text") throw new InvalidOperationException($"the editor opened while the last one faded has not the keyboard ('{FocusedName()}' has)");
            Ui.Click(ui.Find("Cancel", ControlType.Button, exact: true));
            Closed();
            Ui.WaitUntil(() => Attached() == "PASTE-EDITED text", TimeSpan.FromSeconds(10), $"the attached file to hold the edited text (it reads '{Attached()}')");
            Ui.Click(ui.Find("Remove Pasted Text.txt", ControlType.Button, exact: true));
            Ui.WaitUntil(() => ui.TryFind("Pasted Text.txt", ControlType.Button, exact: true) is null, TimeSpan.FromSeconds(10), "the card to go");
        });

        Do("48-toast-reply", "a reply typed into an approval toast rejects the request with that note; a replayed or plain toast only opens the session (the Windows toast itself is not shown to an isolated instance)", () =>
        {
            var toasts = env["D1V_TEST_TOAST_FILE"]!;
            string[] Shown() { try { return File.ReadAllLines(toasts + ".shown"); } catch (IOException) { return []; } }
            void Activate(string arguments, string typed) => File.WriteAllLines(toasts, [arguments, typed]);
            OpenSession(ui);
            var before = Shown().Length;
            Send(ui, "call write {\"path\":\"toast.txt\",\"content\":\"x\"}");
            ui.Find("Allow Once", ControlType.Button, timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => Shown().Skip(before).Any(l => l.StartsWith("action=rejectwithnote;", StringComparison.Ordinal)), TimeSpan.FromSeconds(20), "the approval toast");
            var reply = Shown().Skip(before).Last(l => l.StartsWith("action=rejectwithnote;", StringComparison.Ordinal));
            _window!.TryGetCurrentPattern(WindowPattern.Pattern, out var pattern);
            ((WindowPattern)pattern).SetWindowVisualState(WindowVisualState.Minimized);
            Activate(reply, "toast reply please");
            Thread.Sleep(2500);
            ((WindowPattern)pattern).SetWindowVisualState(WindowVisualState.Normal);
            Ui.BringToFront(_window!);
            Ui.WaitUntil(() => ui.TryFind("Allow Once", ControlType.Button) is null, TimeSpan.FromSeconds(30), "the request to be answered");
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
            Ui.Click(ui.Find("Rejected, ", ControlType.Button, timeout: TimeSpan.FromSeconds(20)));
            ui.Find("Note: toast reply please", timeout: TimeSpan.FromSeconds(10));
            if (File.Exists(Path.Combine(project, "toast.txt"))) throw new InvalidOperationException("the rejected write happened");

            // The same toast again, and a click on its body: both only open the session.
            foreach (var arguments in new[] { reply, reply.Replace("rejectwithnote", "open").Split(";request=")[0] })
            {
                Ui.Keys("ctrl+n");
                ui.Find("First message", ControlType.Edit, timeout: TimeSpan.FromSeconds(15));
                Activate(arguments, "");
                ui.Find("Message", ControlType.Edit, exact: true, timeout: TimeSpan.FromSeconds(20));
                ui.Find("Rejected, ", ControlType.Button, timeout: TimeSpan.FromSeconds(10));
            }
        });

        Do("49-title-search-splitter", "the title bar renames a session (Enter) and Escape leaves it; Ctrl+K filters the sessions and Escape clears it; a double click resets the sidebar's width", () =>
        {
            OpenSession(ui);
            AutomationElement Title() => ui.Find("Session title", ControlType.Edit, timeout: TimeSpan.FromSeconds(10));
            void Retitle(string text, string key)
            {
                Ui.MouseClick(Title(), right: false);
                Ui.Keys("ctrl+a");
                Ui.Type(text);
                Ui.Keys(key);
                Thread.Sleep(800);
            }
            int Rows(string name) => Ui.All(_window!).Count(e => Ui.TypeOf(e) == ControlType.Group && Ui.NameOf(e).Contains(name, StringComparison.Ordinal));
            var sessions = Rows("E2E check");
            Retitle("Renamed by hand", "enter");
            Ui.WaitUntil(() => Rows("Renamed by hand") == 1, TimeSpan.FromSeconds(10), "the sidebar to show the new name");
            Retitle("Never saved", "escape");
            if (ValueOf(Title()) != "Renamed by hand" || Rows("Never saved") != 0) throw new InvalidOperationException($"Escape kept '{ValueOf(Title())}'");

            Ui.Keys("ctrl+k");
            Ui.Type("Renamed by");
            Ui.WaitUntil(() => Rows("E2E check") == 0 && Rows("Renamed by hand") == 1, TimeSpan.FromSeconds(10), "the search to leave the one match");
            Ui.Keys("escape");
            Ui.WaitUntil(() => Rows("E2E check") == sessions - 1, TimeSpan.FromSeconds(10), "Escape to clear the search");
            Retitle("E2E check", "enter");
            Ui.WaitUntil(() => Rows("E2E check") == sessions, TimeSpan.FromSeconds(10), "the old name back");

            Ui.MouseClick(Composer(ui), right: false);
            TabTo("SidebarSplitter", 8);
            var splitter = AutomationElement.FocusedElement;
            var start = splitter.Current.BoundingRectangle;
            Ui.Keys("shift+right");
            Thread.Sleep(400);
            var moved = splitter.Current.BoundingRectangle;
            if (moved.Left <= start.Left) throw new InvalidOperationException("the sidebar did not widen");
            var (x, y) = ((int)(moved.Left + moved.Width / 2), (int)(moved.Top + moved.Height / 2));
            Ui.MouseClickAt(x, y, right: false);
            Ui.MouseClickAt(x, y, right: false);
            Ui.WaitUntil(() => Math.Abs(splitter.Current.BoundingRectangle.Left - start.Left) <= 1, TimeSpan.FromSeconds(5), "a double click to reset the width");
        });
    }

    private static string FocusedId()
    {
        try { return AutomationElement.FocusedElement.Current.AutomationId; }
        catch (Exception e) when (e is ElementNotAvailableException or System.Runtime.InteropServices.COMException) { return ""; }
    }

    private static void TabTo(string id, int limit)
    {
        for (var i = 0; i < limit && FocusedId() != id; i++)
        {
            Ui.Keys("tab");
            Thread.Sleep(250);
        }
        if (FocusedId() != id) throw new InvalidOperationException($"Tab did not reach {id} (focus is on '{FocusedName()}')");
    }

    private static string Escape(string text) => "\"" + text.Replace("\r", "\\r").Replace("\n", "\\n") + "\"";

    /// <summary>Sends a message of several lines (Shift+Enter between them) from the composer.</summary>
    private static void SendLines(Ui ui, params string[] lines)
    {
        Ui.BringToFront(_window!);
        Ui.MouseClick(Composer(ui), right: false);
        Ui.Keys("ctrl+a");
        Ui.Keys("back");
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) Ui.Keys("shift+enter");
            if (lines[i].Length > 0) Ui.Type(lines[i]);
        }
        Thread.Sleep(400);
        Ui.Keys("enter");
    }

    /// <summary>
    /// Drags from the left of <paramref name="from"/> to the right of <paramref name="to"/> in the newest
    /// answer block that has them (the end may be in a later block), presses Ctrl+C and returns the
    /// clipboard with plain line breaks. The user's own message is skipped: it reads differently.
    /// </summary>
    private static string DragCopy(Ui ui, string from, string to)
    {
        var blocks = Ui.All(_window!)
            .Where(e => e.TryGetCurrentPattern(TextPattern.Pattern, out _) && Ui.TypeOf(e) != ControlType.Edit)
            .Select(e => (Element: e, Text: ((TextPattern)e.GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1)))
            // Not the user's own message, nor the announcer (a point-sized block that reads the answer out).
            .Where(b => !b.Text.Contains('`') && b.Element.Current.BoundingRectangle.Width > 40 && !b.Element.Current.IsOffscreen)
            .ToList();
        var at = blocks.FindLastIndex(b => b.Text.Contains(from, StringComparison.Ordinal));
        if (at < 0) throw new InvalidOperationException($"no answer text holds '{from}': {string.Join(" | ", blocks.Select(b => b.Text))}");
        var end = blocks.FindIndex(at, b => b.Text.Contains(to, StringComparison.Ordinal));
        if (end < 0) throw new InvalidOperationException($"no answer text holds '{to}' after '{from}'");
        System.Windows.Rect Box(AutomationElement block, string text, bool last)
        {
            // XAML's text blocks have no FindText: the range is moved there character by character.
            var document = ((TextPattern)block.GetCurrentPattern(TextPattern.Pattern)).DocumentRange;
            var index = document.GetText(-1).IndexOf(text, StringComparison.Ordinal);
            var range = document.Clone();
            range.MoveEndpointByRange(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.Start);
            range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, index + text.Length);
            range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, index);
            if (range.GetText(-1) != text) throw new InvalidOperationException($"the range for '{text}' reads '{range.GetText(-1)}'");
            var boxes = range.GetBoundingRectangles();
            if (boxes.Length == 0) throw new InvalidOperationException($"'{text}' has no place on screen");
            return last ? boxes[^1] : boxes[0];
        }
        var a = Box(blocks[at].Element, from, last: false);
        var z = Box(blocks[end].Element, to, last: true);
        // A click first: a press on text that is already selected would not start a new selection.
        Thread.Sleep(700);
        Ui.MouseClickAt((int)a.Left + 1, (int)(a.Top + a.Height / 2), right: false);
        // A click elsewhere first, so the press below is never the second half of a double click.
        Thread.Sleep(700);
        OnSta(System.Windows.Forms.Clipboard.Clear);
        Ui.Drag((int)a.Left + 1, (int)(a.Top + a.Height / 2), (int)Math.Ceiling(z.Right) - 1, (int)(z.Top + z.Height / 2));
        Ui.Keys("ctrl+c");
        Thread.Sleep(400);
        return ClipboardText().Replace("\r\n", "\n").Replace('\r', '\n');
    }

    /// <summary>Types a built-in command and sends it (the first Enter may only accept the menu's row).</summary>
    private static void RunCommand(Ui ui, string command)
    {
        var composer = Composer(ui);
        Ui.MouseClick(composer, right: false);
        Ui.Keys("ctrl+a");
        Ui.Keys("back");
        Ui.Type(command);
        Thread.Sleep(600);
        Ui.Keys("enter");
        Thread.Sleep(600);
        if (ui.TryFind("Message", ControlType.Edit, exact: true) is { } after && ValueOf(after).Trim() == command) Ui.Keys("enter");
    }

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception e) { error = e; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw error;
    }

    private static string ClipboardText()
    {
        var text = "";
        try { OnSta(() => text = System.Windows.Forms.Clipboard.GetText()); } catch (System.Runtime.InteropServices.ExternalException) { }
        return text;
    }

    private static void Shot(string name)
    {
        try { Ui.Capture(_window!, Path.Combine(_shots, name + ".png")); }
        catch (Exception e) { Console.WriteLine("screenshot: " + e.Message); }
    }

    private static void ModelOffline(Ui ui, FakeModelServer model)
    {
        Do("26-model-offline", "with the model server offline the failed turn says so in one localized line (raw text behind Details) and offers Retry, which completes once the server is back", () =>
        {
            model.GoOffline();
            var sent = Stopwatch.StartNew();
            try
            {
                Send(ui, "offline retry please");
                ui.Find(OfflineSummary, timeout: TimeSpan.FromMinutes(5));
                Console.WriteLine($"   the error showed {sent.Elapsed.TotalSeconds:F0} s after sending");
                // In the tree is not on screen: the transcript follows the failed turn down to Retry.
                Ui.WaitUntil(() => AboveComposer(ui, ui.TryFind(OfflineSummary)) && AboveComposer(ui, ui.TryFind("Retry", ControlType.Button, exact: true)),
                    TimeSpan.FromSeconds(10), "the error and Retry to be on screen, above the composer");
                // The raw text is not on the page until Details is clicked.
                if (ui.TryFind("os error") is not null) throw new InvalidOperationException("the raw error is shown without Details");
                Ui.Click(ui.Find("Details", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(5)));
                ui.Find("os error", timeout: TimeSpan.FromSeconds(5));
                Ui.Capture(_window!, Path.Combine(_shots, "26-offline.png"));
            }
            finally
            {
                model.GoOnline();
            }
            Ui.Click(ui.Find("Retry", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
            ui.Find("offline-done", timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => ui.TryFind("Retry", ControlType.Button, exact: true) is null, TimeSpan.FromSeconds(10), "Retry to go once the turn completed");
        });
    }

    private static bool AboveComposer(Ui ui, AutomationElement? row)
    {
        if (row is null || row.Current.IsOffscreen) return false;
        var bounds = row.Current.BoundingRectangle;
        return !bounds.IsEmpty && bounds.Bottom <= Composer(ui).Current.BoundingRectangle.Top;
    }

    private const string InterruptedNotice = "The local service restarted; this turn was interrupted.";

    /// <summary>Fails when the process exits or stops responding within <paramref name="span"/>.</summary>
    private static void StaysAlive(int pid, TimeSpan span)
    {
        var until = DateTime.UtcNow + span;
        while (DateTime.UtcNow < until)
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) throw new InvalidOperationException($"D1V exited (code 0x{p.ExitCode:X8})");
            Thread.Sleep(1000);
        }
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.Responding) throw new InvalidOperationException("D1V is not responding");
        }
        catch (ArgumentException) { throw new InvalidOperationException("D1V exited"); }
    }

    /// <summary>Kills the d1vd of this run (the -Daemon binary or the copy next to D1V.exe); returns how many were killed.</summary>
    private static int KillDaemon(string app)
    {
        var paths = new[] { _daemon, Path.Combine(Path.GetDirectoryName(app)!, "d1vd.exe") }
            .Select(p => Path.GetFullPath(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var killed = 0;
        foreach (var p in Process.GetProcessesByName("d1vd"))
        {
            using (p)
            {
                try
                {
                    if (p.MainModule?.FileName is { } file && paths.Contains(Path.GetFullPath(file)))
                    {
                        p.Kill();
                        p.WaitForExit(5000);
                        killed++;
                    }
                }
                catch (Exception) { }
            }
        }
        return killed;
    }

    /// <summary>
    /// The demo daemon's phone asks to get in (a real one needs a paired device): the dialog's answer
    /// reaches the daemon and the device is connected.
    /// </summary>
    private static void CloudRequest(string app, string root, EgressGuard guard)
    {
        var start = new ProcessStartInfo(app) { UseShellExecute = false, ArgumentList = { "--isolated", "--demo", "--demo-account", "--lang", "en-US" } };
        start.Environment["D1V_APP_DATA"] = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        start.Environment["D1V_TEST_MODE"] = "1";
        start.Environment.Remove("D1V_DAEMON_ENDPOINT");
        guard.Apply(start);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("D1V did not start");
        var ui = new Ui(process.Id);
        try
        {
            _window = ui.MainWindow(TimeSpan.FromSeconds(60));
            Ui.BringToFront(_window);
            Do("37-cloud-computer-request", "a phone's request to use this PC shows its code, and Allow lets it in", () =>
            {
                var avery = ui.Find("Avery", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(30));
                Ui.Click(avery);
                Ui.Click(ui.Find("Cloud Computer", exact: true, timeout: TimeSpan.FromSeconds(10)));
                // The code is read digit by digit.
                ui.Find("4 8 2 1 9 3", timeout: TimeSpan.FromSeconds(20));
                Shot("37a-cloud-request");
                Ui.Click(ui.Find("Allow", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(5)));
                Ui.Click(avery);
                ui.Find("1 device connected", timeout: TimeSpan.FromSeconds(15));
                Ui.Keys("escape");
            });
        }
        finally
        {
            try { if (!process.HasExited) { process.CloseMainWindow(); if (!process.WaitForExit(5000)) process.Kill(entireProcessTree: true); } }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// A second launch on a fresh profile against the fake d1v.ai account backend: email sign-in with the
    /// demo code, a revoked session that asks to sign in again, and sign-out. Never a real account.
    /// </summary>
    private static void SignIn(string app, string daemon, string root, string modelBaseUrl, EgressGuard guard)
    {
        var localHome = Directory.CreateDirectory(Path.Combine(root, "local")).FullName;
        var appData = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        // Hosted (PAI) models answer from the fake model server: the account's environment points there.
        using var backend = new FakeAccountServer(modelBaseUrl: modelBaseUrl);
        var start = new ProcessStartInfo(app) { UseShellExecute = false, ArgumentList = { "--isolated", "--lang", "en-US" } };
        start.Environment["D1V_LOCAL_HOME"] = localHome;
        start.Environment["D1V_APP_DATA"] = appData;
        start.Environment["D1V_DAEMON_BIN"] = daemon;
        start.Environment["D1V_TEST_MODE"] = "1";
        start.Environment["D1V_TRACE_EXCEPTIONS"] = "1";
        start.Environment["D1V_API_BASE_URL"] = backend.BaseUrl;
        start.Environment["D1V_RELAY_URL"] = backend.BaseUrl;
        // Test seam: while this file exists the app has no network path (Windows itself is not touched).
        var offline = Path.Combine(root, "offline.flag");
        File.Delete(offline);
        start.Environment["D1V_TEST_OFFLINE_FILE"] = offline;
        start.Environment.Remove("D1V_DAEMON_ENDPOINT");
        guard.Apply(start);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("D1V did not start");
        var ui = new Ui(process.Id);
        try
        {
            _window = ui.MainWindow(TimeSpan.FromSeconds(60));
            Ui.BringToFront(_window);
            Do("22-signed-in", "email sign-in against the fake account backend shows the account in the sidebar", () =>
            {
                ContinueWithEmail(ui);
                Ui.TypeInto(ui.Find("Email", ControlType.Edit, exact: true, timeout: TimeSpan.FromSeconds(10)), D1V.Core.Account.DemoAccountBackend.DemoEmail);
                Ui.Chord(Ui.VK_RETURN);
                Ui.TypeInto(ui.Find("Verification code", ControlType.Edit, timeout: TimeSpan.FromSeconds(20)), D1V.Core.Account.DemoAccountBackend.DemoCode);
                Ui.Chord(Ui.VK_RETURN);
                var account = ui.Find("Avery", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(30));
                ExpectLoopbackModels(localHome, modelBaseUrl);
                // The account menu's header: who and which plan, and this PC's name.
                Ui.Click(account);
                ui.Find("This PC: ", timeout: TimeSpan.FromSeconds(10));
                Shot("22a-account-menu");
                Ui.Keys("escape");
            });
            Do("22b-cloud-computer", "Cloud Computer turns on against the fake relay (the daemon registers and connects), keeps the PC awake, and turns off", () =>
            {
                OpenSettings();
                var settings = ui.Window(w => Ui.NameOf(w).Contains("Settings", StringComparison.Ordinal), what: "Settings window");
                Ui.Click(ui.Find("Cloud Computer", ControlType.ListItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
                Ui.Click(ui.Find("Cloud Computer", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
                ui.Find("Ready for your phone", timeout: TimeSpan.FromSeconds(60));
                Ui.WaitUntil(() => backend.RelayConnections == 1, TimeSpan.FromSeconds(10), "the daemon to hold the relay connection");
                ui.Find("Keep this PC awake", timeout: TimeSpan.FromSeconds(10));
                Shot("22b-cloud-computer-on");
                Ui.Click(ui.Find("Cloud Computer", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
                ui.Find("Use this PC from your phone too", timeout: TimeSpan.FromSeconds(30));
                Ui.WaitUntil(() => backend.RelayConnections == 0, TimeSpan.FromSeconds(10), "the relay connection to close");
                if (settings.TryGetCurrentPattern(WindowPattern.Pattern, out var w)) ((WindowPattern)w).Close();
                Ui.BringToFront(_window!);
            });
            Do("43b-cloud-computer-offline", "with the relay out of reach Cloud Computer says it is retrying, and is ready again once the relay is back", () =>
            {
                OpenSettings();
                var settings = ui.Window(w => Ui.NameOf(w).Contains("Settings", StringComparison.Ordinal), what: "Settings window");
                AutomationElement Switch() => ui.Find("Cloud Computer", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10));
                try
                {
                    Ui.Click(ui.Find("Cloud Computer", ControlType.ListItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
                    Ui.Click(Switch());
                    ui.Find("Ready for your phone", timeout: TimeSpan.FromSeconds(60));
                    backend.RelayDown = true;
                    ui.Find("This PC cannot reach the relay service", timeout: TimeSpan.FromSeconds(60));
                    ui.Find("No connection, retrying", timeout: TimeSpan.FromSeconds(10));
                    Shot("43b-relay-down");
                    backend.RelayDown = false;
                    ui.Find("Ready for your phone", timeout: TimeSpan.FromSeconds(120));
                    Ui.Click(Switch());
                    ui.Find("Use this PC from your phone too", timeout: TimeSpan.FromSeconds(30));
                }
                finally
                {
                    backend.RelayDown = false;
                    if (settings.TryGetCurrentPattern(WindowPattern.Pattern, out var w)) ((WindowPattern)w).Close();
                    Ui.BringToFront(_window!);
                }
            });
            Do("38-cloud-terminal", "a cloud shell opens against the fake workspace, takes typing, reconnects after the connection drops, and ends", () =>
            {
                Ui.BringToFront(_window!);
                Ui.Click(ui.Find("Avery", ControlType.Button, exact: true));
                Ui.Click(ui.Find("Terminal", ControlType.MenuItem, timeout: TimeSpan.FromSeconds(10)));
                Ui.Click(ui.Find("Open a shell in the workspace", ControlType.Button, timeout: TimeSpan.FromSeconds(20)));
                ui.Find("Connected", timeout: TimeSpan.FromSeconds(30));
                Thread.Sleep(1000);
                Ui.Type("hello shell");
                Ui.Chord(Ui.VK_RETURN);
                Heard(backend, "shell input: hello shell", 1);
                Thread.Sleep(800);
                Shot("38a-shell-output");
                // The keys went to the terminal and nowhere else: the drop command cuts the socket.
                Ui.Type("drop");
                Ui.Chord(Ui.VK_RETURN);
                Heard(backend, "shell open sh1", 2);
                ui.Find("Connected", timeout: TimeSpan.FromSeconds(30));
                Thread.Sleep(800);
                Ui.Type("after reconnect");
                Ui.Chord(Ui.VK_RETURN);
                Heard(backend, "shell input: after reconnect", 1);
                Thread.Sleep(800);
                Shot("38b-shell-reconnected");
                Ui.Click(ui.Find("End session", ControlType.Button, exact: true));
                ui.Find("Programs still running", timeout: TimeSpan.FromSeconds(10));
                // The dialog is a popup: its button comes before the page's in the tree.
                Ui.Click(Ui.All(_window!).First(e => Ui.TypeOf(e) == ControlType.Button && Ui.NameOf(e) == "End session"));
                Heard(backend, "shell closed sh1", 1);
                ui.Find("Open a shell in the workspace", ControlType.Button, timeout: TimeSpan.FromSeconds(10));
            });
            Do("39-cloud-chat", "a project's chat sends a message, streams the answer, and picks the stream up again after it drops", () =>
            {
                Ui.BringToFront(_window!);
                Ui.Click(ui.Find("Avery", ControlType.Button, exact: true));
                Ui.Click(ui.Find("Projects", ControlType.MenuItem, timeout: TimeSpan.FromSeconds(10)));
                var project = backend.Backend.Projects.Select(p => p.Name).FirstOrDefault() ?? throw new InvalidOperationException("the fake account has no project");
                Ui.Click(ui.Find(project, timeout: TimeSpan.FromSeconds(20)));
                Ui.Click(ui.Find("Chat", exact: true, timeout: TimeSpan.FromSeconds(20)));
                ui.Find("Ready", exact: true, timeout: TimeSpan.FromSeconds(30));
                Ui.TypeInto(ui.Find("Message", ControlType.Edit, exact: true, timeout: TimeSpan.FromSeconds(10)), "hello cloud");
                Ui.Chord(Ui.VK_RETURN);
                ui.Find("cloud-done", timeout: TimeSpan.FromSeconds(30));
                Ui.TypeInto(ui.Find("Message", ControlType.Edit, exact: true), "drop once");
                Ui.Chord(Ui.VK_RETURN);
                Heard(backend, "chat stream 2", 1);
                ui.Find("Cloud answer to drop once cloud-done", timeout: TimeSpan.FromSeconds(30));
                Shot("39-cloud-chat");
            });
            Do("43-offline", "offline, the title bar says so, the account menu's cloud rows are disabled and say why on hover, an open cloud page is marked as out of date; all of it recovers when the connection returns", () =>
            {
                string[] rows = ["Projects", "Terminal", "Community", "Plan & Usage", "Account"];
                AutomationElement Row(string name) => ui.Find(name, ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10));
                Ui.BringToFront(_window!);
                Ui.Click(ui.Find("Avery", ControlType.Button, exact: true));
                Ui.Click(Row("Projects"));
                var project = backend.Backend.Projects.Select(p => p.Name).First();
                ui.Find(project, timeout: TimeSpan.FromSeconds(20));
                try
                {
                    File.WriteAllText(offline, "");
                    ui.Find("Offline", ControlType.Text, timeout: TimeSpan.FromSeconds(10), exact: true);
                    ui.Find("This may be out of date", timeout: TimeSpan.FromSeconds(10));
                    Ui.Click(ui.Find("Avery", ControlType.Button, exact: true));
                    foreach (var name in rows)
                        if (Row(name).Current.IsEnabled) throw new InvalidOperationException($"'{name}' is enabled offline");
                    // A disabled row still says why when the pointer rests on it.
                    var r = Row("Terminal").Current.BoundingRectangle;
                    Ui.MoveTo((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2));
                    ui.Find("Unavailable while offline", timeout: TimeSpan.FromSeconds(6));
                    Ui.CaptureScreenArea(_window!, Path.Combine(_shots, "43a-offline-menu.png"));
                    Ui.Keys("escape");
                    Shot("43c-offline-page");
                }
                finally { File.Delete(offline); }
                Ui.WaitUntil(() => ui.TryFind("Offline", ControlType.Text, exact: true) is null && ui.TryFind("This may be out of date") is null,
                    TimeSpan.FromSeconds(10), "the offline marks to go");
                Ui.Click(ui.Find("Avery", ControlType.Button, exact: true));
                foreach (var name in rows)
                    if (!Row(name).Current.IsEnabled) throw new InvalidOperationException($"'{name}' stayed disabled");
                Ui.Keys("escape");
            });
            Do("43c-offline-uncached-page", "offline, a cloud page that was never loaded says it needs a connection rather than looking empty, and loads once the connection returns", () =>
            {
                const string needs = "This page needs a connection to d1v.ai";
                Ui.BringToFront(_window!);
                // The Account page is opened online; Plan & Usage, reached from it, has not been.
                Ui.Click(ui.Find("Avery", ControlType.Button, exact: true));
                Ui.Click(ui.Find("Account", ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
                var plan = ui.Find("Plan & Usage", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(20));
                try
                {
                    File.WriteAllText(offline, "");
                    ui.Find("Offline", ControlType.Text, timeout: TimeSpan.FromSeconds(10), exact: true);
                    Ui.Click(plan);
                    ui.Find(needs, timeout: TimeSpan.FromSeconds(10));
                    Shot("43c-offline-uncached-page");
                }
                finally { File.Delete(offline); }
                Ui.WaitUntil(() => ui.TryFind(needs) is null, TimeSpan.FromSeconds(20), "the page to load once back online");
            });
            Do("23-session-expired", "when the backend revokes the session, the app asks to sign in again", () =>
            {
                using (var http = new System.Net.Http.HttpClient()) http.GetStringAsync(backend.BaseUrl + "/__test/revoke").GetAwaiter().GetResult();
                OpenSettings();
                var settings = ui.Window(w => Ui.NameOf(w).Contains("Settings", StringComparison.Ordinal), what: "Settings window");
                Ui.Click(ui.Find("Account", ControlType.ListItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
                ui.Find("Your session has expired", timeout: TimeSpan.FromSeconds(30));
                if (settings.TryGetCurrentPattern(WindowPattern.Pattern, out var w)) ((WindowPattern)w).Close();
            });
            Do("24-signed-out", "after signing in again, Sign Out (confirmed) returns to the sign-in page", () =>
            {
                Ui.BringToFront(_window!);
                ContinueWithEmail(ui);
                Ui.TypeInto(ui.Find("Email", ControlType.Edit, exact: true, timeout: TimeSpan.FromSeconds(10)), D1V.Core.Account.DemoAccountBackend.DemoEmail);
                Ui.Chord(Ui.VK_RETURN);
                Ui.TypeInto(ui.Find("Verification code", ControlType.Edit, timeout: TimeSpan.FromSeconds(20)), D1V.Core.Account.DemoAccountBackend.DemoCode);
                Ui.Chord(Ui.VK_RETURN);
                var avery = ui.Find("Avery", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(30));
                // Signing in again reads the existing project's .env: the daemon must still be pointed at this PC.
                ExpectLoopbackModels(localHome, modelBaseUrl);
                Ui.Click(avery);
                Ui.Click(ui.Find("Sign Out", ControlType.MenuItem, timeout: TimeSpan.FromSeconds(10)));
                Ui.Click(ui.Find("Sign Out", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
                ui.Find("Sign in to D1V", timeout: TimeSpan.FromSeconds(20));
            });
            Do("24b-sign-in-offline", "offline, the sign-in screen says so and its sign-in buttons are off while local use stays available; they return with the connection", () =>
            {
                const string notice = "Sign-in needs an internet connection";
                bool Enabled(string name) => ui.Find(name, ControlType.Button, timeout: TimeSpan.FromSeconds(10)).Current.IsEnabled;
                Ui.BringToFront(_window!);
                try
                {
                    File.WriteAllText(offline, "");
                    ui.Find(notice, timeout: TimeSpan.FromSeconds(10));
                    Ui.WaitUntil(() => !Enabled("Continue with"), TimeSpan.FromSeconds(10), "the sign-in buttons to be disabled");
                    if (!Enabled("Use Local Workbench Without an Account")) throw new InvalidOperationException("local use is disabled offline");
                    Shot("24b-sign-in-offline");
                }
                finally { File.Delete(offline); }
                Ui.WaitUntil(() => ui.TryFind(notice) is null && Enabled("Continue with"), TimeSpan.FromSeconds(10), "the sign-in buttons to return");
            });
        }
        finally
        {
            try { if (!process.HasExited) { process.CloseMainWindow(); if (!process.WaitForExit(5000)) process.Kill(entireProcessTree: true); } }
            catch (Exception) { }
            StopDaemon(daemon, localHome);
        }
    }

    private static void Heard(FakeAccountServer backend, string line, int times) =>
        Ui.WaitUntil(() => backend.Cloud.Log.Count(l => l == line) >= times, TimeSpan.FromSeconds(30), $"the fake workspace to see '{line}' {times} time(s)");

    /// <summary>Waits until d1vd holds the account's default environment, and fails unless its models are the fake server.</summary>
    private static void ExpectLoopbackModels(string localHome, string modelBaseUrl)
    {
        string? Url()
        {
            try
            {
                var file = Directory.EnumerateFiles(localHome, "account.json", SearchOption.AllDirectories).FirstOrDefault();
                if (file is null) return null;
                using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
                if (!json.RootElement.TryGetProperty("default_env", out var env) || env.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
                return env.TryGetProperty("base_url", out var url) && url.ValueKind == System.Text.Json.JsonValueKind.String ? url.GetString() : "(none: d1vd would use the real PAI)";
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return null; }
        }
        Ui.WaitUntil(() => Url() is not null, TimeSpan.FromSeconds(30), "d1vd to receive the account's default environment");
        if (Url() != modelBaseUrl) throw new InvalidOperationException($"d1vd's account models point at {Url()}, not the fake server {modelBaseUrl}");
    }

    /// <summary>
    /// Waits for the refusal ("… a protected location"). If an approval card comes instead, rejects it
    /// (nothing runs) and fails the step.
    /// </summary>
    private static void ExpectRefusal(Ui ui, string tool)
    {
        // Counted before the turn: the refusal ends the turn with the tool's "Done" line.
        var done = $"Done: the {tool} tool finished.";
        int Count() => Ui.All(_window!).Count(e => Ui.NameOf(e).Contains(done, StringComparison.Ordinal));
        var before = Count();
        Ui.WaitUntil(() => Count() > before || ui.Exists("Allow Once", ControlType.Button), TimeSpan.FromSeconds(60), "the turn to end or an approval card");
        if (ui.TryFind("Allow Once", ControlType.Button) is not null)
        {
            Ui.Click(ui.Find("Reject", ControlType.Button, exact: true));
            throw new InvalidOperationException("an approval card was offered instead of a refusal (rejected)");
        }
        // The collapsed row says it was refused and why (a long reason is cut there, with "…").
        Ui.WaitUntil(() => Ui.All(_window!).Any(e => Ui.TypeOf(e) == ControlType.Button && Ui.NameOf(e).StartsWith("Refused:", StringComparison.Ordinal)
            && Ui.NameOf(e).Contains("protected lo", StringComparison.Ordinal)), TimeSpan.FromSeconds(10), "the row to say the call was refused");
    }

    /// <summary>A step that cannot run on this PC (for example no Pinyin keyboard); reported as SKIP.</summary>
    private sealed class SkipException(string reason) : Exception(reason);

    /// <summary><c>serve [--port N]</c>: the fake model server until the process is killed (for hand-driven checks and the soak).</summary>
    private static int Serve(string[] args)
    {
        var port = args.Length > 1 && args[0] == "--port" ? int.Parse(args[1]) : 0;
        using var model = new FakeModelServer(port);
        Console.WriteLine($"fake model server at {model.BaseUrl}");
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    /// <summary>
    /// <c>account-serve [--port N] [--model-url URL]</c>: the fake d1v.ai account backend until the process is killed
    /// (sign-in checks). Without <c>--model-url</c> its projects' hosted models point at a closed local port.
    /// </summary>
    private static int AccountServe(string[] args)
    {
        string? Value(string name) => Array.IndexOf(args, name) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        using var backend = new FakeAccountServer(int.TryParse(Value("--port"), out var port) ? port : 0, Value("--model-url"));
        Console.WriteLine($"fake account backend at {backend.BaseUrl} (email {D1V.Core.Account.DemoAccountBackend.DemoEmail}, code {D1V.Core.Account.DemoAccountBackend.DemoCode})");
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static int ModelServe(string[] args)
    {
        using var model = new FakeModelServer(args.Length > 1 && args[0] == "--port" ? int.Parse(args[1]) : 0);
        Console.WriteLine($"fake model server at {model.BaseUrl} (keyless)");
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);

    /// <summary>The name of an app element in the title bar that lies under the caption buttons, or null.</summary>
    private static string? TitleBarOverlap()
    {
        string[] captionIds = ["Minimize", "Maximize", "Close"];
        var all = Ui.All(_window!).ToList();
        var captions = all.Where(e => Ui.TypeOf(e) == ControlType.Button && captionIds.Contains(e.Current.AutomationId)).Select(e => e.Current.BoundingRectangle).ToList();
        if (captions.Count == 0) return null;
        var left = captions.Min(r => r.Left);
        var bottom = captions.Max(r => r.Bottom);
        foreach (var e in all)
        {
            if (Ui.TypeOf(e) != ControlType.Button || captionIds.Contains(e.Current.AutomationId)) continue;
            var r = e.Current.BoundingRectangle;
            if (r.IsEmpty || double.IsInfinity(r.Left) || r.Width <= 0 || e.Current.IsOffscreen) continue;
            if (r.Top < bottom && r.Right > left + 1) return $"'{Ui.NameOf(e)}' [{r.Left:0},{r.Top:0} {r.Width:0}x{r.Height:0}]";
        }
        return null;
    }

    private static string FocusedName() => Ui.NameOf(AutomationElement.FocusedElement);

    private static string ValueOf(AutomationElement e) =>
        e.TryGetCurrentPattern(ValuePattern.Pattern, out var p) ? ((ValuePattern)p).Current.Value : "";

    private static AutomationElement Composer(Ui ui) => ui.Find("Message", ControlType.Edit, exact: true);

    private static void Send(Ui ui, string text)
    {
        Ui.BringToFront(_window!);
        // A draft left in the composer (a returned or rewound message) is replaced.
        var composer = Composer(ui);
        composer.SetFocus();
        Ui.Chord(Ui.VK_CONTROL, (ushort)'A');
        Ui.TypeInto(composer, text);
        Ui.Chord(Ui.VK_RETURN);
    }

    /// <summary>Back to the session from a page: its row in the sidebar.</summary>
    private static void OpenSession(Ui ui)
    {
        Ui.BringToFront(_window!);
        // A row is a Group; the title bar and a row's tooltip carry the same name (a click on the tooltip lands on whatever is under it).
        var row = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => Ui.TypeOf(e) == ControlType.Group && Ui.NameOf(e).Contains("E2E check", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(10), "the session row");
        Ui.MouseClick(row, right: false);
        ui.Find("Message", ControlType.Edit, exact: true, timeout: TimeSpan.FromSeconds(10));
    }

    /// <summary>Opens the "E2E check" session whose transcript shows <paramref name="text"/>.</summary>
    private static void OpenSessionWith(Ui ui, string text)
    {
        var watch = Stopwatch.StartNew();
        var tried = 0;
        bool Shows(TimeSpan within)
        {
            var until = Stopwatch.StartNew();
            do
            {
                if (ui.TryFind(text) is not null) return true;
                Thread.Sleep(300);
            }
            while (until.Elapsed < within);
            return false;
        }
        void Found() => Console.WriteLine($"   the session with '{text}' showed after {tried} rows, {watch.Elapsed.TotalSeconds:F1} s");
        while (watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            Ui.BringToFront(_window!);
            // Session rows are Groups. Their titles, tooltips and the window's title carry the same name:
            // clicking each of those too took minutes with many sessions.
            var rows = Ui.All(_window!).Where(e => Ui.TypeOf(e) == ControlType.Group && Ui.NameOf(e).Contains("E2E check", StringComparison.Ordinal)).ToList();
            // The app opens the last session again by itself.
            if (Shows(TimeSpan.FromSeconds(1))) { Found(); return; }
            foreach (var row in rows)
            {
                Ui.MouseClick(row, right: false);
                tried++;
                if (Shows(TimeSpan.FromSeconds(3))) { Found(); return; }
            }
            Thread.Sleep(2000);
        }
        throw new InvalidOperationException($"no session shows '{text}'");
    }

    private static void ContextMenu(Ui ui, string rowName, string item)
    {
        Ui.BringToFront(_window!);
        var row = ui.FindScrolled(rowName, _window!, TimeSpan.FromSeconds(15));
        Ui.MouseClick(row, right: true);
        Ui.Click(ui.Find(item, ControlType.MenuItem, timeout: TimeSpan.FromSeconds(10)));
    }

    /// <summary>Settings opens from the account menu or with Ctrl+, (the sidebar has no button of its own).</summary>
    private static void OpenSettings()
    {
        Ui.BringToFront(_window!);
        Ui.Chord(Ui.VK_CONTROL, 0xBC /* VK_OEM_COMMA */);
    }

    /// <summary>Email sits behind Other Sign-In Options, as on the Mac.</summary>
    private static void ContinueWithEmail(Ui ui)
    {
        Ui.Click(ui.Find("Other Sign-In Options", timeout: TimeSpan.FromSeconds(30)));
        Ui.Click(ui.Find("Continue with Email", ControlType.Button, timeout: TimeSpan.FromSeconds(10)));
    }

    /// <summary>No turn is running: the composer has neither its Stop button nor the "Stopping…" one.</summary>
    private static bool TurnOver(Ui ui) =>
        ui.TryFind("Stop (Ctrl+.)", ControlType.Button, exact: true) is null && ui.TryFind("Stopping", ControlType.Button) is null;

    private static bool Do(string name, string proves, Action action, bool closeAfter = false)
    {
        // With --only, the setup steps always run (every later step needs the session).
        if (_only is not null && string.CompareOrdinal(name, "05") >= 0 && !_only.Contains(name)) return true;
        Console.WriteLine($"-- {name} [{DateTime.Now:HH:mm:ss.f}]");
        var watch = Stopwatch.StartNew();
        string? error = null;
        string? skipped = null;
        try { action(); }
        catch (SkipException e) { skipped = "skipped: " + e.Message; }
        // The report keeps the message; the console also keeps the type and where it was thrown.
        catch (Exception e) { error = e.Message; Console.WriteLine("   " + e); }
        if (error is not null && _window is not null)
        {
            // What the window holds, for finding out why a step failed.
            try
            {
                var tree = Ui.All(_window).Select(e => $"{Ui.TypeOf(e)?.ProgrammaticName}\t{Ui.NameOf(e)}");
                File.WriteAllLines(Path.Combine(_shots, name + "-tree.txt"), tree);
            }
            catch (Exception) { }
        }
        string? shot = null;
        try { if (_window is not null) shot = Ui.Capture(_window, Path.Combine(_shots, name + (error is null ? "" : "-failed") + ".png")); }
        catch (Exception e) { error ??= "screenshot: " + e.Message; }
        // Never the main window: a step that fails before reaching its own window must not end the run.
        if (closeAfter && _window is not null && Ui.NameOf(_window).Contains("Settings", StringComparison.Ordinal) && _window.TryGetCurrentPattern(WindowPattern.Pattern, out var w))
        {
            try { ((WindowPattern)w).Close(); } catch (Exception) { }
        }
        Steps.Add(new Step(name, proves, error is null, error ?? skipped, shot));
        Console.WriteLine((error is null ? skipped is null ? "   pass" : "   " + skipped : "   FAIL: " + error) + $" ({watch.Elapsed.TotalSeconds:F0} s)");
        return error is null;
    }

    /// <summary>Stops the scratch daemon (its background tasks end with it).</summary>
    private static void StopDaemon(string daemon, string localHome)
    {
        try
        {
            var stop = new ProcessStartInfo(daemon) { UseShellExecute = false, ArgumentList = { "--stop" }, CreateNoWindow = true };
            stop.Environment["D1V_LOCAL_HOME"] = localHome;
            using var p = Process.Start(stop);
            p?.WaitForExit(15000);
        }
        catch (Exception e) { Console.WriteLine($"could not stop d1vd: {e.Message}"); }
    }
}
