using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Automation;

namespace D1V.E2E;

/// <summary>
/// The pointer and keyboard walkthrough: code-block menu, image preview, drag and drop, the session
/// row's menu, the side panel's splitter, a comment on diff lines, read aloud and (last) the tray.
/// </summary>
public static partial class Program
{
    private static void Walkthrough(Ui ui, string project, IDictionary<string, string?> env)
    {
        var scratch = Path.Combine(Path.GetDirectoryName(project)!, "walk");
        Directory.CreateDirectory(scratch);

        Do("50-code-block-menu", "right-clicking a code block offers Copy code, which puts the code on the clipboard, and Save as, which writes it to the chosen file", () =>
        {
            OpenSession(ui);
            Send(ui, "markdown please");
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(60), "the turn to end");
            const string Code = "var answer = 42;\nConsole.WriteLine(answer);";
            void Menu(string item)
            {
                var block = Ui.Wait(() => Ui.All(_window!).LastOrDefault(e => Ui.TypeOf(e) != ControlType.Edit && !e.Current.IsOffscreen
                    && ReadText(e) is { } text && text.StartsWith("var answer", StringComparison.Ordinal)), TimeSpan.FromSeconds(20), "the code block");
                var at = block.Current.BoundingRectangle;
                Ui.MouseClickAt((int)at.Left + 20, (int)at.Top + 8, right: true);
                Ui.Click(ui.Find(item, ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
            }
            OnSta(System.Windows.Forms.Clipboard.Clear);
            Menu("Copy code");
            Ui.WaitUntil(() => ClipboardText().Replace("\r\n", "\n").TrimEnd('\n') == Code, TimeSpan.FromSeconds(10), $"the code on the clipboard (it reads '{ClipboardText()}')");
            var saved = Path.Combine(scratch, "snippet-saved.cs");
            File.Delete(saved);
            Menu("Save as…");
            SaveAs(saved);
            Ui.WaitUntil(() => File.Exists(saved) && File.ReadAllText(saved).Replace("\r\n", "\n").TrimEnd('\n') == Code, TimeSpan.FromSeconds(30), "the saved code");
            Ui.BringToFront(_window!);
            // The header offers the same, and a selection in the code can be copied from that menu too.
            var language = ui.Find("csharp", ControlType.Text, exact: true).Current.BoundingRectangle;
            Ui.MouseClickAt((int)language.Left + 4, (int)(language.Top + language.Height / 2), right: true);
            ui.Find("Save as…", ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10));
            Ui.Keys("escape");
            DragCopy(ui, "var", "42");
            OnSta(System.Windows.Forms.Clipboard.Clear);
            var spot = Ui.CursorSpot();
            Ui.MouseClickAt(spot.X - 6, spot.Y, right: true);
            Ui.Click(ui.Find("Copy", ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
            Ui.WaitUntil(() => ClipboardText().Contains("var answer = 42", StringComparison.Ordinal) && !ClipboardText().Contains("Console", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10), $"the selection on the clipboard (it reads '{ClipboardText()}')");
        });

        Do("51-image-preview", "a pasted image and pasted files become cards; the image preview steps through the images with its buttons and the arrow keys and gives the composer the keyboard back", () =>
        {
            OpenSession(ui);
            var red = Picture(scratch, "red.png", Color.Firebrick);
            var blue = Picture(scratch, "blue.png", Color.SteelBlue);
            var notes = Path.Combine(scratch, "walk-notes.txt");
            File.WriteAllText(notes, "dropped notes");
            Ui.MouseClick(Composer(ui), right: false);
            Ui.Keys("ctrl+a");
            Ui.Keys("back");
            OnSta(() => { using var image = Image.FromFile(red); System.Windows.Forms.Clipboard.SetImage(image); });
            Ui.Keys("ctrl+v");
            Ui.WaitUntil(() => Cards(ui).Count == 1, TimeSpan.FromSeconds(20), "the pasted image's card");
            var pasted = Cards(ui)[0];
            OnSta(() => System.Windows.Forms.Clipboard.SetFileDropList([blue, notes]));
            Ui.Keys("ctrl+v");
            Ui.WaitUntil(() => Cards(ui).Count == 3, TimeSpan.FromSeconds(20), $"the pasted files' cards ({string.Join(", ", Cards(ui))})");
            Ui.Click(ui.Find(pasted, ControlType.Button, exact: true));
            AutomationElement Button(string name) => ui.Find(name, ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10));
            void Showing(string name, bool first) => Ui.WaitUntil(() => ui.TryFind(name, ControlType.Image, exact: true) is not null
                && Button("Previous Image").Current.IsEnabled != first && Button("Next Image").Current.IsEnabled == first, TimeSpan.FromSeconds(5), $"the preview to show {name}");
            Showing(pasted, first: true);
            Ui.Click(Button("Next Image"));
            Showing("blue.png", first: false);
            Ui.Keys("left");
            Showing(pasted, first: true);
            Ui.Keys("right");
            Showing("blue.png", first: false);
            Thread.Sleep(500);
            Shot("51a-preview");
            Ui.Click(Button("Previous Image"));
            Showing(pasted, first: true);
            Ui.Keys("escape");
            Ui.WaitUntil(() => ui.TryFind("Next Image", ControlType.Button, exact: true) is null, TimeSpan.FromSeconds(10), "the preview to close");
            Ui.WaitUntil(() => FocusedName() == "Message", TimeSpan.FromSeconds(5), $"the composer to have the keyboard ('{FocusedName()}' has)");
            RemoveCards(ui);
        });

        Do("52-drag-and-drop", "files dragged from outside onto the composer become cards, and a folder dropped on the session list opens New Session for it", () =>
        {
            OpenSession(ui);
            var green = Picture(scratch, "green.png", Color.SeaGreen);
            var text = Path.Combine(scratch, "dropped.txt");
            File.WriteAllText(text, "dropped text");
            var target = Composer(ui).Current.BoundingRectangle;
            var effect = DragDropFiles.Drag([green, text], (int)(target.Left + target.Width / 2), (int)(target.Top + target.Height / 2));
            Ui.BringToFront(_window!);
            Ui.WaitUntil(() => Cards(ui).Order().SequenceEqual(["dropped.txt", "green.png"]), TimeSpan.FromSeconds(20), $"the dropped files' cards ({effect}; {string.Join(", ", Cards(ui))})");
            Shot("52a-dropped");
            RemoveCards(ui);
            var folder = Path.Combine(scratch, "dropped-folder");
            Directory.CreateDirectory(folder);
            var row = SessionRow(ui, "E2E check").Current.BoundingRectangle;
            effect = DragDropFiles.Drag([folder], (int)(row.Left + row.Width / 2), (int)(row.Top + row.Height / 2));
            Ui.BringToFront(_window!);
            ui.Find("First message", ControlType.Edit, timeout: TimeSpan.FromSeconds(20));
            ui.Find("dropped-folder", timeout: TimeSpan.FromSeconds(10));
        });

        Do("53-session-menu", "every item of a session row's menu: rename, emoji, new window, reveal, copy path, stop tasks, close and reopen, archive", () => SessionMenu(ui, project));

        Do("54-panel-splitter", "the side panel's splitter resizes by dragging and by the arrow keys, Enter and a double click reset it, and the width shown is the width saved", () =>
        {
            OpenSession(ui);
            var toggle = ui.Find("Side panel", ControlType.Button, exact: true);
            if (toggle.TryGetCurrentPattern(TogglePattern.Pattern, out var state) && ((TogglePattern)state).Current.ToggleState != ToggleState.On) Ui.Click(toggle);
            Ui.Chord(Ui.VK_CONTROL, Ui.VK_SHIFT, (ushort)'D');
            var splitter = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => e.Current.AutomationId == "PanelSplitter" && !e.Current.IsOffscreen), TimeSpan.FromSeconds(10), "the panel's splitter");
            var scale = Ui.GetDpiForWindow(new IntPtr(_window!.Current.NativeWindowHandle)) / 96.0;
            var settings = Path.Combine(env["D1V_APP_DATA"]!, "settings.json");
            double Saved() => System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(settings))!["sidePanelWidth"]?.GetValue<double>() ?? 540;
            double At() => splitter.Current.BoundingRectangle.Left;
            (int X, int Y) Middle()
            {
                var r = splitter.Current.BoundingRectangle;
                return ((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2));
            }
            void Reset()
            {
                var (x, y) = Middle();
                Ui.MouseClickAt(x, y, right: false);
                Ui.MouseClickAt(x, y, right: false);
                Thread.Sleep(600);
            }
            Reset();
            var start = At();
            // Narrower first: the default may already be all the window has room for.
            var (fromX, fromY) = Middle();
            Ui.Drag(fromX, fromY, fromX + (int)(50 * scale), fromY);
            Thread.Sleep(500);
            if (At() - start < 30 * scale) throw new InvalidOperationException($"dragging moved the splitter {At() - start}px");
            var dragged = Saved();
            // Tab to it (Shift+Tab goes back from the panel's content).
            Ui.MouseClick(Composer(ui), right: false);
            for (var i = 0; i < 40 && FocusedId() != "PanelSplitter"; i++) { Ui.Keys("tab"); Thread.Sleep(150); }
            if (FocusedId() != "PanelSplitter") throw new InvalidOperationException($"Tab did not reach the panel's splitter ('{FocusedName()}' has the keyboard)");
            void Arrow(string key, double change)
            {
                var (at, saved) = (At(), Saved());
                Ui.Keys(key);
                Thread.Sleep(600);
                if (Math.Abs(At() - at + change * scale) > 2) throw new InvalidOperationException($"{key} moved the splitter {At() - at}px");
                if (Math.Abs(Saved() - saved - change) > 1) throw new InvalidOperationException($"{key} saved {Saved()} after {saved}, not {change:+0;-0} DIP more");
            }
            Arrow("left", 10);
            Arrow("right", -10);
            Arrow("shift+left", 40);
            Arrow("shift+right", -40);
            Ui.Keys("enter");
            Thread.Sleep(600);
            if (Math.Abs(At() - start) > 2 || Math.Abs(Saved() - 540) > 1) throw new InvalidOperationException($"Enter left the splitter at {At()} (not {start}), saved {Saved()} (dragged to {dragged})");
        });

        Do("55-diff-comment", "selected diff lines can be commented on; the comment is sent to the session with the file, line numbers and quoted text", () =>
        {
            OpenSession(ui);
            Send(ui, "call write {\"path\":\"review-me.txt\",\"content\":\"alpha line\\nbeta line\\ngamma line\\n\"}");
            Ui.Click(ui.Find("Allow Once", ControlType.Button, timeout: TimeSpan.FromSeconds(60)));
            ui.Find("Done: the write tool finished.", timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
            Ui.Chord(Ui.VK_CONTROL, Ui.VK_SHIFT, (ushort)'D');
            var header = ui.Find("review-me.txt, +", ControlType.Button, timeout: TimeSpan.FromSeconds(20));
            Ui.Click(header);
            var diff = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => !e.Current.IsOffscreen && Ui.TypeOf(e) != ControlType.Edit
                && ReadText(e) is { } t && t.Contains("beta line", StringComparison.Ordinal) && t.Contains("gamma line", StringComparison.Ordinal)
                && t.Contains("+", StringComparison.Ordinal) && !t.Contains("call write", StringComparison.Ordinal)), TimeSpan.FromSeconds(10), "the diff's text");
            var r = diff.Current.BoundingRectangle;
            var line = r.Height / Math.Max(1, ReadText(diff)!.TrimEnd().Split('\n', '\r').Count(l => l.Length > 0));
            // From inside the second line to the end of the third.
            var count = ReadText(diff)!.Contains("@@", StringComparison.Ordinal) ? 4 : 3;
            line = r.Height / count;
            Ui.Drag((int)r.Left + 2, (int)(r.Top + line * (count - 2) + line / 2), (int)r.Right - 2, (int)(r.Top + line * (count - 1) + line / 2));
            var add = ui.Find("Add comment", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10));
            Ui.Click(add);
            var input = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => Ui.TypeOf(e) == ControlType.Edit && !e.Current.IsOffscreen && e.Current.HasKeyboardFocus),
                TimeSpan.FromSeconds(10), "the comment field to have the keyboard");
            var send = ui.Find("Send", ControlType.Button, exact: true);
            if (send.Current.IsEnabled) throw new InvalidOperationException("an empty comment can be sent");
            Ui.Type("please rename these");
            Shot("55a-comment");
            Ui.Click(ui.Find("Send", ControlType.Button, exact: true));
            var sent = Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => Ui.NameOf(e).StartsWith("You: ", StringComparison.Ordinal)
                && Ui.NameOf(e).Contains("review-me.txt #", StringComparison.Ordinal)), TimeSpan.FromSeconds(30), "the comment in the transcript");
            var message = Ui.NameOf(sent);
            if (!message.Contains("#+2–+3", StringComparison.Ordinal) || !message.Contains("please rename these", StringComparison.Ordinal) || !message.Contains("beta line", StringComparison.Ordinal))
                throw new InvalidOperationException($"the comment reads '{message}'");
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(60), "the turn to end");
        });

        Do("56-read-aloud", "Read aloud turns into Stop reading while it speaks, stops on request and goes back by itself at the end", () =>
        {
            OpenSession(ui);
            Send(ui, "say a long answer about reading aloud, one two three four five six seven eight nine ten eleven twelve");
            ui.Find("You said: say a long answer", timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
            // The button under the newest answer (a right click on the answer's text opens the text's own menu).
            void ReadAloud() => Ui.Click(Ui.Wait(() => Ui.All(_window!).LastOrDefault(e => Ui.TypeOf(e) == ControlType.Button && Ui.NameOf(e) == "Read aloud"),
                TimeSpan.FromSeconds(10), "Read aloud under the answer"));
            ReadAloud();
            var stop = ui.Find("Stop reading", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10));
            Shot("56a-speaking");
            Thread.Sleep(1000);
            Ui.Click(stop);
            Ui.WaitUntil(() => ui.TryFind("Stop reading", ControlType.Button, exact: true) is null, TimeSpan.FromSeconds(5), "Stop reading to go");
            Send(ui, "ok");
            ui.Find("You said: ok", timeout: TimeSpan.FromSeconds(60));
            Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
            ReadAloud();
            ui.Find("Stop reading", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10));
            Ui.WaitUntil(() => ui.TryFind("Stop reading", ControlType.Button, exact: true) is null, TimeSpan.FromSeconds(60), "the reading to end by itself");
            var log = Path.Combine(env["D1V_APP_DATA"]!, "logs", "app.log");
            if (File.Exists(log) && ReadShared(log).Contains("Speech playback failed", StringComparison.Ordinal)) throw new InvalidOperationException("playback failed (see app.log)");
        });
    }

    private static void SessionMenu(Ui ui, string project)
    {
        Ui.BringToFront(_window!);
        Ui.Keys("ctrl+n");
        Ui.TypeInto(ui.Find("First message", ControlType.Edit, timeout: TimeSpan.FromSeconds(15)), "menu target please");
        Ui.Keys("enter");
        ui.Find("You said: menu target please", timeout: TimeSpan.FromSeconds(60));
        Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
        Thread.Sleep(1500); // the daemon names the session
        var name = "E2E check";
        var folder = "";
        AutomationElement Item(string item)
        {
            Ui.BringToFront(_window!);
            Ui.MouseClick(SessionRow(ui, name), right: true);
            return ui.Find(item, ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10));
        }
        void Choose(string item) => Ui.Click(Item(item));
        int Rows() => Ui.All(_window!).Count(e => Ui.TypeOf(e) == ControlType.Group && Ui.NameOf(e).Contains("Menu target", StringComparison.Ordinal) && !e.Current.IsOffscreen);

        // The new session's row is the selected one.
        var selected = SessionRow(ui, name);
        Ui.MouseClick(selected, right: false);
        ui.Find("You said: menu target please", timeout: TimeSpan.FromSeconds(10));
        Choose("Rename");
        ui.Find("Session title", ControlType.Edit, timeout: TimeSpan.FromSeconds(10));
        Ui.WaitUntil(() => FocusedName() == "Session title", TimeSpan.FromSeconds(5), $"the rename field to have the keyboard ('{FocusedName()}' has)");
        Ui.Keys("ctrl+a");
        Ui.Type("Menu target");
        Ui.Keys("enter");
        name = "Menu target";
        Ui.WaitUntil(() => Rows() == 1, TimeSpan.FromSeconds(10), "the row to take the new name");

        Choose("Change Emoji…");
        Ui.Click(ui.Find("🚀", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
        Ui.WaitUntil(() => Ui.All(_window!).Any(e => Ui.NameOf(e) == "🚀" && Ui.TypeOf(e) == ControlType.Text && !e.Current.IsOffscreen), TimeSpan.FromSeconds(10), "the row to show the emoji");

        // The keyboard's way in: Shift+F10 on the selected row.
        Ui.MouseClick(SessionRow(ui, name), right: false);
        Ui.Keys("shift+f10");
        ui.Find("Copy Path", ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10));
        Ui.Keys("escape");

        OnSta(System.Windows.Forms.Clipboard.Clear);
        Choose("Copy Path");
        Ui.WaitUntil(() => (folder = ClipboardText()).Length > 0 && Directory.Exists(folder), TimeSpan.FromSeconds(10), $"the folder's path on the clipboard ('{ClipboardText()}')");

        // Explorer opens a window of its own: only one that was not there before is closed again.
        var before = ExplorerWindows().Select(w => w.Current.NativeWindowHandle).ToHashSet();
        Choose("Reveal in File Explorer");
        var leaf = Path.GetFileName(folder.TrimEnd('\\'));
        var opened = Ui.Wait(() => ExplorerWindows().FirstOrDefault(w => !before.Contains(w.Current.NativeWindowHandle) && Ui.NameOf(w).Contains(leaf, StringComparison.OrdinalIgnoreCase)),
            TimeSpan.FromSeconds(30), $"File Explorer to show {leaf}");
        Ui.PostMessage(new IntPtr(opened.Current.NativeWindowHandle), 0x0010, IntPtr.Zero, IntPtr.Zero);
        Thread.Sleep(1000);

        Choose("Open in New Window");
        var second = ui.Window(w => w.Current.ClassName == "WinUIDesktopWin32WindowClass" && w.Current.NativeWindowHandle != _window!.Current.NativeWindowHandle
            && Ui.NameOf(w).Contains("Menu target", StringComparison.Ordinal), TimeSpan.FromSeconds(20), "the session's own window");
        Ui.BringToFront(second);
        var field = Ui.Wait(() => Ui.All(second).FirstOrDefault(e => Ui.TypeOf(e) == ControlType.Edit && Ui.NameOf(e) == "Message"), TimeSpan.FromSeconds(10), "its composer");
        Ui.MouseClick(field, right: false);
        Ui.Type("from the second window");
        Ui.Keys("enter");
        Ui.WaitUntil(() => Ui.All(second).Any(e => Ui.NameOf(e).Contains("You said: from the second window", StringComparison.Ordinal)), TimeSpan.FromSeconds(60), "the answer in that window");
        Ui.Capture(second, Path.Combine(_shots, "53a-window.png"));
        ((WindowPattern)second.GetCurrentPattern(WindowPattern.Pattern)).Close();
        Ui.WaitUntil(() => ui.Windows().All(w => w.Current.NativeWindowHandle != second.Current.NativeWindowHandle), TimeSpan.FromSeconds(10), "that window to close");
        Ui.BringToFront(_window!);
        ui.Find("You said: from the second window", timeout: TimeSpan.FromSeconds(20));

        if (Item("Stop All Tasks of This Session").Current.IsEnabled) throw new InvalidOperationException("Stop All Tasks is offered with no task running");
        Ui.Keys("escape");
        Send(ui, "start a background task");
        if (ui.TryFind("Allow Once", ControlType.Button) is null) Thread.Sleep(2000);
        if (ui.TryFind("Allow Once", ControlType.Button) is { } allow) Ui.Click(allow);
        ui.Find("Done: the shell tool finished.", timeout: TimeSpan.FromSeconds(60));
        Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");
        Ui.WaitUntil(() =>
        {
            var enabled = Item("Stop All Tasks of This Session").Current.IsEnabled;
            if (!enabled) Ui.Keys("escape");
            return enabled;
        }, TimeSpan.FromSeconds(20), "Stop All Tasks to be offered");
        Choose_Open("Stop All Tasks of This Session");
        Ui.WaitUntil(() =>
        {
            var enabled = Item("Stop All Tasks of This Session").Current.IsEnabled;
            Ui.Keys("escape");
            return !enabled;
        }, TimeSpan.FromSeconds(30), "the task to stop");
        // Stopping a task leaves a note that starts a turn of its own.
        Thread.Sleep(2000);
        Ui.WaitUntil(() => TurnOver(ui), TimeSpan.FromSeconds(30), "the turn to end");

        Choose("Close session");
        Ui.WaitUntil(() => Rows() == 0, TimeSpan.FromSeconds(10), "the row to go");
        // Closed sessions are reopened from the archive button's menu.
        void Archived() => Ui.Click(ui.Find("Restore archived projects", ControlType.Button, exact: true, timeout: TimeSpan.FromSeconds(10)));
        Archived();
        Ui.Click(ui.Find("Reopen closed session", ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
        Ui.Click(ui.Find("Menu target", ControlType.MenuItem, timeout: TimeSpan.FromSeconds(10)));
        Ui.WaitUntil(() => Rows() == 1, TimeSpan.FromSeconds(10), "the reopened row");

        Choose("Archive");
        Ui.WaitUntil(() => Rows() == 0, TimeSpan.FromSeconds(10), "the archived row to go");
        Archived();
        Thread.Sleep(500);
        if (ui.TryFind("Reopen closed session", ControlType.MenuItem, exact: true) is not null) throw new InvalidOperationException("an archived session is offered for reopening");
        Ui.Keys("escape");

        void Choose_Open(string item) => Ui.Click(ui.Find(item, ControlType.MenuItem, exact: true, timeout: TimeSpan.FromSeconds(10)));
    }

    /// <summary>The tray's menu through the test seam; Quit is last, so this is the run's last step.</summary>
    private static void Tray(Ui ui, IDictionary<string, string?> env) =>
        Do("58-tray", "the notification-area icon's menu opens D1V, New Session, Background Tasks and Settings, a click on the icon restores the window, and Quit ends the app (through the test seam: an isolated instance shows no icon)", () =>
        {
            var file = env["D1V_TEST_TRAY_FILE"]!;
            void Send(string command)
            {
                Ui.WaitUntil(() => !File.Exists(file), TimeSpan.FromSeconds(10), "the last tray command to be taken");
                File.WriteAllText(file, command);
            }
            File.Delete(file + ".shown");
            Send("menu");
            Ui.WaitUntil(() => File.Exists(file + ".shown"), TimeSpan.FromSeconds(10), "the menu");
            Thread.Sleep(200);
            var menu = File.ReadAllLines(file + ".shown").Select(l => l == "-" ? "-" : l.Split('\t') is var p ? p[0] + " " + p[2] : l).ToList();
            var wanted = new[] { "1 Open D1V", "2 New Session", "3 Background Tasks", "-", "4 Settings", "-", "9 Quit D1V" };
            if (!menu.Where(l => !l.StartsWith("0 ", StringComparison.Ordinal)).SequenceEqual(wanted)) throw new InvalidOperationException("the menu reads " + string.Join(", ", menu));
            Ui.BringToFront(_window!);
            var window = (WindowPattern)_window!.GetCurrentPattern(WindowPattern.Pattern);
            void Minimized()
            {
                window.SetWindowVisualState(WindowVisualState.Minimized);
                Thread.Sleep(800);
            }
            void Restored(string after) => Ui.WaitUntil(() => window.Current.WindowVisualState != WindowVisualState.Minimized, TimeSpan.FromSeconds(10), $"{after} to restore the window");
            Minimized();
            Send("activate");
            Restored("a click on the icon");
            Minimized();
            Send("1");
            Restored("Open D1V");
            Send("2");
            ui.Find("First message", ControlType.Edit, timeout: TimeSpan.FromSeconds(10));
            Send("3");
            ui.Find("Has Ports", timeout: TimeSpan.FromSeconds(20));
            Send("4");
            var settings = ui.Window(w => Ui.NameOf(w).Contains("Settings", StringComparison.Ordinal), TimeSpan.FromSeconds(20), "Settings");
            ((WindowPattern)settings.GetCurrentPattern(WindowPattern.Pattern)).Close();
            using var app = Process.GetProcessById(_window!.Current.ProcessId);
            Send("9");
            if (!app.WaitForExit(20000)) throw new InvalidOperationException("Quit D1V left the app running");
            _window = null;
        });

    private static IEnumerable<AutomationElement> ExplorerWindows() =>
        AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "CabinetWClass")).Cast<AutomationElement>();

    private static AutomationElement SessionRow(Ui ui, string name) =>
        Ui.Wait(() => Ui.All(_window!).FirstOrDefault(e => Ui.TypeOf(e) == ControlType.Group && Ui.NameOf(e).Contains(name, StringComparison.Ordinal)
            && !e.Current.IsOffscreen), TimeSpan.FromSeconds(10), $"the session row '{name}'");

    private static string? ReadText(AutomationElement e) =>
        e.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) ? ((TextPattern)pattern).DocumentRange.GetText(-1) : null;

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }

    private static string Picture(string folder, string name, Color color)
    {
        var path = Path.Combine(folder, name);
        using var bitmap = new Bitmap(320, 200);
        using (var g = Graphics.FromImage(bitmap)) g.Clear(color);
        bitmap.Save(path, ImageFormat.Png);
        return path;
    }

    /// <summary>The names of the composer's attachment cards, in order (each has a "Remove name" button).</summary>
    private static List<string> Cards(Ui ui) =>
        Ui.All(_window!).Where(e => Ui.TypeOf(e) == ControlType.Button && Ui.NameOf(e).StartsWith("Remove ", StringComparison.Ordinal) && !e.Current.IsOffscreen)
            .Select(e => Ui.NameOf(e)["Remove ".Length..]).ToList();

    private static void RemoveCards(Ui ui)
    {
        foreach (var name in Cards(ui)) Ui.Click(ui.Find("Remove " + name, ControlType.Button, exact: true));
        Ui.WaitUntil(() => Cards(ui).Count == 0, TimeSpan.FromSeconds(10), "the cards to go");
    }

    /// <summary>Types <paramref name="path"/> into the system's Save dialog that is opening, and accepts it.</summary>
    private static void SaveAs(string path)
    {
        Ui.WaitUntil(() => Ui.ForegroundDescription().Contains("#32770", StringComparison.Ordinal), TimeSpan.FromSeconds(30), "the Save dialog (" + Ui.ForegroundDescription() + ")");
        Thread.Sleep(1000);
        Ui.Keys("ctrl+a");
        Ui.Type(path);
        Ui.Keys("enter");
    }
}
