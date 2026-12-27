using System.Text.RegularExpressions;
using D1V.Core.Localization;

namespace D1V.Core.ComputerUse;

/// <summary>Which apps each session may use. In memory: a restarted app asks again.</summary>
public sealed class ComputerGrants
{
    private readonly object _gate = new();
    private readonly Dictionary<string, HashSet<string>> _granted = new(StringComparer.Ordinal);

    public void Grant(string session, ComputerAppIdentity app)
    {
        lock (_gate)
        {
            if (!_granted.TryGetValue(session, out var set)) _granted[session] = set = new(StringComparer.Ordinal);
            set.Add(app.GrantKey);
        }
    }

    public bool Allows(string session, ComputerAppIdentity app)
    {
        lock (_gate) return _granted.TryGetValue(session, out var set) && set.Contains(app.GrantKey);
    }

    public void Forget(string session)
    {
        lock (_gate) _granted.Remove(session);
    }

    public void Clear()
    {
        lock (_gate) _granted.Clear();
    }
}

/// <summary>The window one call works in: the granted one, pinned by handle, process and program.</summary>
public sealed record ComputerTarget(string Session, long Window, int ProcessId, ComputerAppIdentity App, CancellationToken Cancellation)
{
    /// <summary>The identity of the one step the user just allowed.</summary>
    public string? Approved { get; init; }
}

public enum ComputerResultState { Verified, Accepted, Unconfirmed }

public sealed record ComputerActionResult(ComputerResultState State, string Output, string? TargetName = null);

public sealed record ComputerTiming(TimeSpan Quiet, TimeSpan PauseLimit, TimeSpan Settle)
{
    public static readonly ComputerTiming Default = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(60));
}

/// <summary>
/// Reads and acts in one window (ComputerUseDriver + BackgroundPolicy on the Mac). Every read and
/// every input is preceded by <see cref="Check"/>: the window is still the granted one, it is still
/// allowed, and, for the mouse and keyboard, it is in front and the user is not using the PC.
/// </summary>
public sealed class ComputerUseEngine(IComputerDriver driver, ComputerGrants grants, ComputerTiming? timing = null)
{
    private const string InUse = "Paused: the user is using this PC right now. Wait for them to finish before retrying.";
    private readonly ComputerTiming _timing = timing ?? ComputerTiming.Default;

    private sealed record Saved(string Session, long Window, Dictionary<string, ComputerElement> Refs, string? Outline);

    private readonly object _gate = new();
    private readonly List<Saved> _snapshots = [];
    /// <summary>Windows where the user allowed clicks on content that cannot be described, by session.</summary>
    private readonly HashSet<(string, long)> _blindClicks = [];
    private int _nextRef = 1;

    public void Forget(string session)
    {
        lock (_gate)
        {
            _snapshots.RemoveAll(s => s.Session == session);
            _blindClicks.RemoveWhere(b => b.Item1 == session);
        }
    }

    // MARK: The check

    public ComputerWindow Check(ComputerTarget target, bool acting, bool input = false, (double X, double Y)? point = null)
    {
        target.Cancellation.ThrowIfCancellationRequested();
        if (driver.SecureDesktop) throw ComputerUseException.Refused("A Windows security prompt or the lock screen is showing; that is left to the user.");
        var window = driver.Window(target.Window) ?? throw ComputerUseException.Failed("The window closed. Take a new computer_snapshot.");
        if (window.ProcessId != target.ProcessId || window.App.GrantKey != target.App.GrantKey)
            throw ComputerUseException.Refused("The window changed to another program. Take a new computer_snapshot.");
        var policy = ComputerAppPolicy.Of(window);
        if (policy.Access == ComputerAccess.Blocked) throw ComputerUseException.Refused(policy.Reason);
        if (acting && policy.Access == ComputerAccess.ReadOnly)
            throw ComputerUseException.Refused($"{window.App.Name} is only read, not operated. {policy.Reason}");
        if (!grants.Allows(target.Session, window.App))
            throw ComputerUseException.Refused($"This session may not use {window.App.Name} yet. Call computer_request_access first.");
        if (input)
        {
            if (driver.ForegroundWindow != target.Window) throw ComputerUseException.Refused("Another window came to the front, so nothing was sent.");
            if (driver.UserIdle < _timing.Quiet) throw ComputerUseException.Refused(InUse);
            if (point is { } p && driver.WindowAt(p.X, p.Y) != target.Window)
                throw ComputerUseException.Refused("Something else covers that point, so nothing was sent.");
        }
        return window;
    }

    private async Task PauseAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + _timing.PauseLimit;
        while (driver.UserIdle < _timing.Quiet)
        {
            if (DateTime.UtcNow >= deadline) throw ComputerUseException.Refused(InUse);
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Before any action: a window in front is only operated once the user pauses.</summary>
    private async Task ReadyAsync(ComputerTarget target)
    {
        if (driver.ForegroundWindow == target.Window) await PauseAsync(target.Cancellation).ConfigureAwait(false);
        Check(target, acting: true);
    }

    /// <summary>Brings the window to the front for the mouse or keyboard.</summary>
    private async Task FrontAsync(ComputerTarget target)
    {
        await PauseAsync(target.Cancellation).ConfigureAwait(false);
        Check(target, acting: true);
        if (driver.ForegroundWindow != target.Window)
        {
            if (!driver.Activate(target.Window)) throw ComputerUseException.Failed("Windows would not bring the window to the front.");
            await Task.Delay(_timing.Settle, target.Cancellation).ConfigureAwait(false);
        }
        await PauseAsync(target.Cancellation).ConfigureAwait(false);
        Check(target, acting: true, input: true);
    }

    // MARK: Reading

    public string Snapshot(ComputerTarget target, string? query, bool full)
    {
        var window = Check(target, acting: false);
        var tree = driver.ReadTree(target.Window, ComputerUseRules.MaxNodes, TimeSpan.FromMilliseconds(2_500), target.Cancellation);
        Saved? prior;
        lock (_gate) prior = _snapshots.LastOrDefault(s => s.Session == target.Session && s.Window == target.Window);
        var known = prior?.Refs.ToDictionary(r => r.Value.Key, r => r.Key, StringComparer.Ordinal) ?? [];
        var refs = new Dictionary<string, ComputerElement>(StringComparer.Ordinal);
        var nodes = new List<ComputerNode>(tree.Elements.Count);
        // A node that adds no line does not deepen the outline.
        var path = new List<(int Raw, int Shown)>();
        foreach (var element in tree.Elements)
        {
            var raw = element.Node.Depth;
            while (path.Count > 0 && path[^1].Raw >= raw) path.RemoveAt(path.Count - 1);
            var node = element.Node with { Depth = path.Count > 0 ? path[^1].Shown : 0 };
            if (node.IsSecure) node = node with { Value = null };
            if (ComputerRoles.Actionable.Contains(node.Role) || node.IsSecure)
            {
                if (!known.Remove(element.Key, out var reference))
                    lock (_gate) reference = "e" + _nextRef++;
                node = node with { Ref = reference };
                refs[reference] = element;
            }
            nodes.Add(node);
            path.Add((raw, node.IsShown ? node.Depth + 1 : node.Depth));
        }
        var text = ComputerOutline.Format(window.App.Name, window.Title, window.Bounds.Width / window.Scale, window.Bounds.Height / window.Scale,
            nodes, query, tree.Truncated);
        // The window was checked before reading; a program that replaced it meanwhile is caught here.
        Check(target, acting: false);
        var complete = string.IsNullOrEmpty(query) && !tree.Truncated && !text.Contains("more element(s) not shown", StringComparison.Ordinal);
        lock (_gate)
        {
            _snapshots.RemoveAll(s => s.Session == target.Session && s.Window == target.Window);
            if (_snapshots.Count >= 12) _snapshots.RemoveAt(0);
            _snapshots.Add(new(target.Session, target.Window, refs, complete ? text : null));
        }
        return full || !complete ? text : ComputerOutline.Changes(prior?.Outline, text);
    }

    public async Task<(byte[] Jpeg, ComputerImageGeometry Geometry, string Title)> CaptureAsync(ComputerTarget target)
    {
        var window = Check(target, acting: false);
        if (window.IsMinimized) throw ComputerUseException.Failed("The window cannot be captured (it is minimized).");
        var geometry = ComputerImageGeometry.For(window.Bounds);
        var jpeg = await driver.CaptureAsync(target.Window, geometry, 0.72, target.Cancellation).ConfigureAwait(false);
        Check(target, acting: false);
        return (jpeg, geometry, window.Title);
    }

    // MARK: Acting

    /// <summary>The element a ref means, as it is now.</summary>
    private ComputerElement Resolve(ComputerTarget target, string reference)
    {
        ComputerElement? saved = null;
        lock (_gate)
        {
            var snapshot = _snapshots.LastOrDefault(s => s.Session == target.Session && s.Window == target.Window && s.Refs.ContainsKey(reference));
            if (snapshot is not null) saved = snapshot.Refs[reference];
        }
        if (saved is null) throw ComputerUseException.Invalid($"Unknown ref {reference}; take a new computer_snapshot of this app first.");
        var now = driver.Describe(saved.Token);
        if (now is null || now.Key != saved.Key || now.Window != target.Window || !now.Node.Enabled)
            throw ComputerUseException.Refused("Control disabled or window changed. Take a new snapshot.");
        return now;
    }

    private static void RequireApproval(ComputerTarget target, string label, string context)
    {
        var identity = $"{target.ProcessId}:{target.Window}:{context}:{label}";
        if (target.Approved != identity) throw new ComputerConfirmationRequired(label, identity);
    }

    private static string Name(ComputerElement element) => element.Node.Name ?? element.Node.RoleName;

    public async Task<ComputerActionResult> PerformAsync(ComputerTarget target, ComputerAction action)
    {
        if (action.Kind == ComputerActionKind.Wait)
        {
            await Task.Delay(action.Milliseconds, target.Cancellation).ConfigureAwait(false);
            return new(ComputerResultState.Accepted, $"Waited {action.Milliseconds} ms.");
        }
        if (action.Kind == ComputerActionKind.Launch)
            return new(ComputerResultState.Accepted, $"{target.App.Name} is running.");
        if (action.Kind == ComputerActionKind.Copy) return await CopyAsync(target).ConfigureAwait(false);
        await ReadyAsync(target).ConfigureAwait(false);
        return action.Kind switch
        {
            ComputerActionKind.RightClick => throw ComputerUseException.Refused("Context menus can capture the user's keyboard. Use a menu path or set_value instead."),
            ComputerActionKind.Menu => ChooseMenu(target, action.Menu),
            ComputerActionKind.Press => await PressAsync(target, action.Keys!).ConfigureAwait(false),
            ComputerActionKind.Type => await TypeAsync(target, action.Text!, action.Ref).ConfigureAwait(false),
            ComputerActionKind.SetValue => SetValue(target, action.Ref!, action.Text!),
            ComputerActionKind.Scroll => await ScrollAsync(target, action).ConfigureAwait(false),
            _ => await ClickAsync(target, action).ConfigureAwait(false),
        };
    }

    // Menus

    private ComputerActionResult ChooseMenu(ComputerTarget target, IReadOnlyList<string> path)
    {
        var items = driver.MenuBar(target.Window);
        if (items.Count == 0) throw ComputerUseException.Failed("The app has no menu bar.");
        var walked = new List<string>();
        var opened = new List<ComputerElement>();
        static string Title(ComputerElement e) => (e.Node.Title ?? "").Replace("&", "");
        try
        {
            for (var index = 0; index < path.Count; index++)
            {
                var wanted = path[index];
                var item = items.FirstOrDefault(i => Title(i).Equals(wanted, StringComparison.OrdinalIgnoreCase))
                    ?? items.FirstOrDefault(i => Title(i).StartsWith(wanted, StringComparison.OrdinalIgnoreCase))
                    ?? throw ComputerUseException.Failed($"No menu item “{wanted}”{(walked.Count == 0 ? "" : " in " + string.Join(" › ", walked))}. "
                        + $"Items: {string.Join(", ", items.Select(Title).Where(t => t.Length > 0).Take(40))}.");
                walked.Add(Title(item));
                var label = string.Join(" › ", walked);
                if (index == path.Count - 1)
                {
                    if (!item.Node.Enabled) throw ComputerUseException.Failed($"{label} is disabled right now.");
                    if (ComputerElementRules.IsSensitive(label)) RequireApproval(target, label, "menu");
                    Check(target, acting: true);
                    if (!driver.Perform(item.Token, ComputerElementOperation.Invoke) && !driver.Perform(item.Token, ComputerElementOperation.Toggle)
                        && !driver.Perform(item.Token, ComputerElementOperation.Select))
                        throw ComputerUseException.Failed($"{label} did not respond.");
                    opened.Clear();
                    return new(ComputerResultState.Accepted, $"Chose {label}.", path[^1]);
                }
                Check(target, acting: true);
                items = driver.Expand(item.Token);
                opened.Add(item);
                if (items.Count == 0) throw ComputerUseException.Failed($"{label} has no submenu.");
            }
            throw ComputerUseException.Invalid("Empty menu path.");
        }
        finally
        {
            // Whatever happens, no menu is left open over the user's work.
            for (var i = opened.Count - 1; i >= 0; i--) driver.Collapse(opened[i].Token);
        }
    }

    // Keys and text

    private ComputerElement FocusedIn(ComputerTarget target)
    {
        var focused = driver.Focused();
        if (focused is null || focused.Window != target.Window)
            throw ComputerUseException.Refused("The requested window does not have the keyboard focus. Click in it first.");
        return focused;
    }

    private ComputerElement InputTarget(ComputerTarget target)
    {
        var focused = FocusedIn(target);
        if (ComputerElementRules.RefuseInput(focused) is { } refusal)
            throw ComputerUseException.Refused(focused.Node.IsSecure ? "The focused field is a password field; the user types passwords themselves." : refusal);
        return focused;
    }

    /// <summary>Keys that may send or delete (the Mac's <c>consequential</c>).</summary>
    private bool Consequential(ComputerTarget target, ComputerKeyChord chord, ComputerElement focused)
    {
        var editing = ComputerRoles.TextRoles.Contains(focused.Node.Role);
        switch (chord.VirtualKey)
        {
            case ComputerKeyChord.Delete when chord.Modifiers.HasFlag(ComputerModifiers.Shift):
                return true;
            case ComputerKeyChord.Delete or ComputerKeyChord.Backspace:
                return !editing;
            case ComputerKeyChord.Return or ComputerKeyChord.Space:
                if (chord.Modifiers.HasFlag(ComputerModifiers.Control)) return true;
                if (focused.Node.Role == "AXButton") return focused.Node.Name is not { } name || ComputerElementRules.IsSensitive(name);
                if (chord.VirtualKey == ComputerKeyChord.Space) return false;
                // Return in a web editor sends the message in chat apps.
                if (focused.Node.Role == "AXTextArea") return focused.IsWeb;
                // Return may press the dialog's default button, which UI Automation does not name:
                // any button that sends or deletes counts.
                return driver.ReadTree(target.Window, 500, TimeSpan.FromMilliseconds(400), target.Cancellation).Elements
                    .Any(e => e.Node.Role == "AXButton" && e.Node.Enabled && e.Node.Name is { } label && ComputerElementRules.IsSensitive(label));
            default:
                return false;
        }
    }

    private int Signature(long window, CancellationToken cancellationToken)
    {
        var hash = new HashCode();
        foreach (var w in driver.Windows()) hash.Add(w.Title);
        hash.Add(driver.Focused()?.Key);
        foreach (var e in driver.ReadTree(window, 500, TimeSpan.FromMilliseconds(150), cancellationToken).Elements)
        {
            hash.Add(e.Node.Title);
            hash.Add(e.Node.IsSecure ? null : e.Node.Value);
            hash.Add(e.Node.Enabled);
            hash.Add(e.Node.Selected);
        }
        return hash.ToHashCode();
    }

    private async Task<bool> ChangedAsync(int before, ComputerTarget target)
    {
        foreach (var delay in new[] { 30, 60, 120, 200 })
        {
            await Task.Delay(delay, target.Cancellation).ConfigureAwait(false);
            if (Signature(target.Window, target.Cancellation) != before) return true;
        }
        return false;
    }

    private const string NoClipboard = "D1V does not use the user's clipboard. Insert the text with type (at the caret) or set_value.";

    private async Task<ComputerActionResult> PressAsync(ComputerTarget target, ComputerKeyChord chord)
    {
        if (chord.LeavesTheApp) throw ComputerUseException.Refused($"{chord.Display} acts on Windows, not on the app.");
        var control = chord.Modifiers == ComputerModifiers.Control;
        if (control && chord.Character == 'v') throw ComputerUseException.Invalid(NoClipboard);
        if (control && chord.Character == 'c') return await CopyAsync(target).ConfigureAwait(false);
        await FrontAsync(target).ConfigureAwait(false);
        var focused = InputTarget(target);
        if (control && chord.Character == 'x')
        {
            var copied = Copied(target, focused, "Cut");
            Check(target, acting: true, input: true);
            driver.SendKey(ComputerKeyChord.Parse("delete"));
            return copied;
        }
        if (Consequential(target, chord, focused)) RequireApproval(target, chord.Display, "key:" + focused.Key);
        var before = Signature(target.Window, target.Cancellation);
        // The focus may have moved while looking: look again, right before the key.
        if (InputTarget(target).Key != focused.Key) throw ComputerUseException.Refused("The focus moved, so nothing was sent.");
        Check(target, acting: true, input: true);
        driver.SendKey(chord);
        return await ChangedAsync(before, target).ConfigureAwait(false)
            ? new(ComputerResultState.Accepted, $"Sent {chord.Display}; the window changed.")
            : new(ComputerResultState.Unconfirmed, $"Unconfirmed: sent {chord.Display}; check with computer_snapshot, and prefer click on a `ref`, set_value or menu.");
    }

    private ComputerActionResult Copied(ComputerTarget target, ComputerElement focused, string verb)
    {
        var text = driver.SelectedText(focused.Token)
            ?? throw ComputerUseException.Failed("No text field or text area has focus; click one first (or read values with computer_snapshot).");
        if (text.Length == 0) throw ComputerUseException.Failed($"Nothing is selected in the focused {focused.Node.RoleName}.");
        return new(ComputerResultState.Accepted,
            $"{verb} {text.Length} characters (the user's clipboard was not used; insert them with type):\n" + ComputerUseRules.Wrap(target.App.Name, text));
    }

    private async Task<ComputerActionResult> CopyAsync(ComputerTarget target)
    {
        var window = Check(target, acting: false);
        // Only reading: a window that is only read is never brought to the front for it.
        if (ComputerAppPolicy.Of(window).Access == ComputerAccess.Allowed && driver.ForegroundWindow != target.Window)
            await FrontAsync(target).ConfigureAwait(false);
        var focused = FocusedIn(target);
        if (focused.Node.IsSecure) throw ComputerUseException.Refused(ComputerElementRules.PasswordField);
        return Copied(target, focused, "Copied");
    }

    private static readonly Regex Runs = new("\r\n|\r|\n|\t|[^\r\n\t]+", RegexOptions.CultureInvariant);

    private async Task<ComputerActionResult> TypeAsync(ComputerTarget target, string text, string? reference)
    {
        var element = reference is null ? null : Resolve(target, reference);
        if (element is not null)
        {
            if (ComputerElementRules.RefuseInput(element) is { } refusal) throw ComputerUseException.Refused(refusal);
            // A one-line field elsewhere takes the text without the keyboard.
            var oneLine = element.Node.Role is "AXTextField" or "AXComboBox" or "AXSearchField";
            if (oneLine && !element.Node.Focused && text.IndexOfAny(['\r', '\n', '\t']) < 0 && driver.Value(element.Token) is { } old)
            {
                Check(target, acting: true);
                if (driver.SetValue(element.Token, old + text))
                    return driver.Value(element.Token) == old + text
                        ? new(ComputerResultState.Verified, "Verified text insertion.", element.Node.Name)
                        : new(ComputerResultState.Unconfirmed, "Unconfirmed: insertion accepted. Check the text before retrying.", element.Node.Name);
            }
        }
        await FrontAsync(target).ConfigureAwait(false);
        if (element is not null)
        {
            Check(target, acting: true, input: true);
            if (!driver.SetFocus(element.Token)) throw ComputerUseException.Failed("The field could not be focused.");
            await Task.Delay(_timing.Settle, target.Cancellation).ConfigureAwait(false);
        }
        var focused = InputTarget(target);
        if (element is not null && focused.Key != element.Key) throw ComputerUseException.Refused("The focus went elsewhere, so nothing was typed.");
        if (!ComputerRoles.TextRoles.Contains(focused.Node.Role)) throw ComputerUseException.Refused($"No editable target: the focus is on a {focused.Node.RoleName}. Use a text field ref.");
        if (text.IndexOfAny(['\r', '\n']) >= 0 && (focused.IsWeb || focused.Node.Role != "AXTextArea"))
            RequireApproval(target, L.T("Typing with Return, which may send"), "return:" + focused.Key);
        var expected = focused.Key;
        var moved = false;
        var sent = 0;
        foreach (Match run in Runs.Matches(text))
        {
            var piece = run.Value;
            var key = piece[0] is '\r' or '\n' ? "return" : piece[0] == '\t' ? "tab" : null;
            var start = 0;
            do
            {
                // Before every piece: the same window, in front, and a field that may take text.
                var now = InputTarget(target);
                if (moved) { expected = now.Key; moved = false; }
                if (now.Key != expected) throw ComputerUseException.Refused($"The focus moved after {sent} characters; the rest was not typed.");
                if (key is null && !ComputerRoles.TextRoles.Contains(now.Node.Role))
                    throw ComputerUseException.Refused($"The focus left the text field after {sent} characters; the rest was not typed.");
                Check(target, acting: true, input: true);
                if (key is not null)
                {
                    driver.SendKey(ComputerKeyChord.Parse(key));
                    moved = true;
                    sent += piece.Length;
                    start = piece.Length;
                }
                else
                {
                    var end = Math.Min(start + 16, piece.Length);
                    if (end < piece.Length && char.IsHighSurrogate(piece[end - 1])) end--;
                    driver.SendText(piece[start..end]);
                    sent += end - start;
                    start = end;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(5), target.Cancellation).ConfigureAwait(false);
            }
            while (start < piece.Length);
        }
        return new(ComputerResultState.Unconfirmed, "Unconfirmed: sent text to focused field.", focused.Node.Name);
    }

    // Values and drop-downs

    private ComputerActionResult SetValue(ComputerTarget target, string reference, string text)
    {
        var element = Resolve(target, reference);
        if (element.Node.IsSecure) throw ComputerUseException.Refused(ComputerElementRules.PasswordField);
        if (ComputerElementRules.RefuseInput(element) is { } refusal) throw ComputerUseException.Refused(refusal);
        if (element.Node.Role is "AXPopUpButton" or "AXMenuButton") return Choose(target, element, text.Trim());
        Check(target, acting: true);
        if (element.Node.Role is "AXCheckBox" or "AXSwitch")
        {
            if (text is not ("0" or "1")) throw ComputerUseException.Invalid("Give \"1\" or \"0\" for a checkbox.");
            if (driver.Value(element.Token) != text && !driver.Perform(element.Token, ComputerElementOperation.Toggle))
                throw ComputerUseException.Failed("The app did not accept the value.");
        }
        else if (!driver.SetValue(element.Token, text)) throw ComputerUseException.Failed("The app did not accept the value.");
        if (driver.Value(element.Token) != text)
            return new(ComputerResultState.Unconfirmed, "Unconfirmed: the app accepted the value but it could not be verified. Read the window.", element.Node.Name);
        var name = element.Node.Name is { } n ? $"“{n}” " : "";
        return new(ComputerResultState.Verified, $"Verified: set {element.Node.RoleName} {name}to “{ComputerAction.Preview(text, 60)}”.", element.Node.Name);
    }

    private ComputerActionResult Choose(ComputerTarget target, ComputerElement button, string wanted)
    {
        if (wanted.Length == 0) throw ComputerUseException.Invalid("Give the item's title in `text`.");
        var label = Name(button);
        if (driver.Value(button.Token) == wanted) return new(ComputerResultState.Verified, $"Verified: {label} is already “{wanted}”.", button.Node.Name);
        if (ComputerElementRules.IsSensitive(wanted)) RequireApproval(target, wanted, "choose:" + button.Key);
        Check(target, acting: true);
        var items = driver.Expand(button.Token);
        try
        {
            var item = items.FirstOrDefault(i => i.Node.Title == wanted)
                ?? items.FirstOrDefault(i => string.Equals(i.Node.Title, wanted, StringComparison.OrdinalIgnoreCase))
                ?? throw ComputerUseException.Failed($"No item “{wanted}” in {label}. Items: {string.Join(", ", items.Select(i => i.Node.Title).Where(t => !string.IsNullOrEmpty(t)).Take(40))}.");
            var title = item.Node.Title ?? wanted;
            Check(target, acting: true);
            if (!item.Node.Enabled || (!driver.Perform(item.Token, ComputerElementOperation.Select) && !driver.Perform(item.Token, ComputerElementOperation.Invoke)))
                throw ComputerUseException.Failed($"“{title}” cannot be chosen right now.");
            return driver.Value(button.Token) == title
                ? new(ComputerResultState.Verified, $"Verified: {label} is now “{title}”.", button.Node.Name)
                : new(ComputerResultState.Unconfirmed, $"Chose “{title}” in {label}. Check with computer_snapshot.", button.Node.Name);
        }
        finally { driver.Collapse(button.Token); }
    }

    // Pointer

    private static readonly Regex CamelCase = new("([a-z])([A-Z])", RegexOptions.CultureInvariant);
    private static readonly Regex Separators = new("[_.-]", RegexOptions.CultureInvariant);

    /// <summary>What the user should allow before this element is pressed, if anything.</summary>
    private static string? Risk(ComputerElement element)
    {
        var node = element.Node;
        if (ComputerRoles.TextRoles.Contains(node.Role)
            || node.Role is "AXRow" or "AXCell" or "AXOutlineRow" or "AXTab" or "AXRadioButton" or "AXDisclosureTriangle") return null;
        if (node.Name is { } name) return ComputerElementRules.IsSensitive(name) ? name : null;
        if (node.Role != "AXButton") return null;
        var words = new[] { element.Help, element.AutomationId }.Where(h => !string.IsNullOrEmpty(h))
            .Select(h => Separators.Replace(CamelCase.Replace(h!, "$1 $2"), " ")).ToArray();
        return words.FirstOrDefault(ComputerElementRules.IsSensitive) ?? (words.Length == 0 ? L.T("Unnamed button") : null);
    }

    private (double X, double Y)? PointFor(ComputerTarget target, ComputerAction action, ComputerWindow window)
    {
        if (action.Point is not { } image) return null;
        return ComputerImageGeometry.For(window.Bounds).ScreenPoint(image.X, image.Y)
            ?? throw ComputerUseException.Invalid($"{(action.Kind == ComputerActionKind.Scroll ? "Scroll" : "Click")} is outside the window.");
    }

    private async Task<ComputerActionResult> ClickAsync(ComputerTarget target, ComputerAction action)
    {
        ComputerElement? hit;
        (double X, double Y)? point = null;
        if (action.Ref is { } reference) hit = Resolve(target, reference);
        else
        {
            // A point means what is on screen there, so the window has to be on top first.
            await FrontAsync(target).ConfigureAwait(false);
            point = PointFor(target, action, Check(target, acting: true))
                ?? throw ComputerUseException.Invalid("Click is outside the window.");
            Check(target, acting: true, input: true, point);
            hit = driver.ElementAt(point.Value.X, point.Value.Y);
            if (hit is not null && hit.Window != target.Window) throw ComputerUseException.Refused("Something else covers that point, so nothing was sent.");
        }
        if (hit is not null)
        {
            var role = hit.Node.Role;
            if (hit.Node.IsSecure) throw ComputerUseException.Refused(ComputerElementRules.PasswordField);
            if (role is "AXMenuButton" or "AXPopUpButton")
                throw ComputerUseException.Refused("A click would open a menu that takes the user's keyboard. Use set_value on this ref with the item's title.");
            if (role == "AXMenuBarItem") throw ComputerUseException.Refused("Use the menu action with the item's path.");
            if (Risk(hit) is { } risk) RequireApproval(target, risk, "click:" + hit.Key);
        }
        else
        {
            var seen = (target.Session, target.Window);
            bool allowed;
            lock (_gate) allowed = _blindClicks.Contains(seen);
            if (!allowed)
            {
                // Nothing says what is there: the user allows it once per window.
                RequireApproval(target, L.T("Click content that cannot be read in “{0}”", Check(target, acting: true).Title), "blind");
                lock (_gate) _blindClicks.Add(seen);
            }
        }
        var label = hit is null ? "" : Name(hit);
        if (hit is not null && action.Kind == ComputerActionKind.Click)
        {
            Check(target, acting: true);
            // A field is clicked to type in it: give it the focus instead of a mouse event.
            if (ComputerRoles.TextRoles.Contains(hit.Node.Role) && driver.SetFocus(hit.Token))
                return new(ComputerResultState.Verified, $"Verified: {label} has the focus.", hit.Node.Name);
            var operations = hit.Node.Role switch
            {
                "AXCheckBox" or "AXSwitch" => new[] { ComputerElementOperation.Toggle },
                "AXRow" or "AXCell" or "AXTab" or "AXRadioButton" => [ComputerElementOperation.Select, ComputerElementOperation.Invoke],
                "AXDisclosureTriangle" => [ComputerElementOperation.ExpandCollapse],
                _ => [ComputerElementOperation.Invoke, ComputerElementOperation.Toggle],
            };
            var before = Signature(target.Window, target.Cancellation);
            Check(target, acting: true);
            // A pattern that fails after being accepted throws: never a second event on top of it.
            if (operations.Any(o => driver.Perform(hit.Token, o)))
                return await ChangedAsync(before, target).ConfigureAwait(false)
                    ? new(ComputerResultState.Accepted, $"Pressed {label}; the window changed.", hit.Node.Name)
                    : new(ComputerResultState.Unconfirmed, $"Unconfirmed: pressed {label}, but nothing visible changed. Check the window before retrying.", hit.Node.Name);
        }
        // The mouse itself.
        await FrontAsync(target).ConfigureAwait(false);
        if (action.Ref is { } again)
        {
            hit = Resolve(target, again);
            if (hit.Bounds.IsEmpty) throw ComputerUseException.Failed("No unique live window at this position.");
            point = (hit.Bounds.CenterX, hit.Bounds.CenterY);
        }
        var at = point!.Value;
        var window = Check(target, acting: true, input: true, at);
        if (!window.Bounds.Contains(at.X, at.Y)) throw ComputerUseException.Refused("No unique live window at this position.");
        var under = driver.ElementAt(at.X, at.Y);
        if (under is { Node.IsSecure: true }) throw ComputerUseException.Refused(ComputerElementRules.PasswordField);
        if (under is not null && under.Window != target.Window) throw ComputerUseException.Refused("Something else covers that point, so nothing was sent.");
        // What is under the pointer may be something else than what was asked for.
        if (under is not null && under.Key != hit?.Key && Risk(under) is { } other) RequireApproval(target, other, "click:" + under.Key);
        var pre = Signature(target.Window, target.Cancellation);
        Check(target, acting: true, input: true, at);
        driver.Click(at.X, at.Y, action.Kind == ComputerActionKind.DoubleClick ? 2 : 1);
        return await ChangedAsync(pre, target).ConfigureAwait(false)
            ? new(ComputerResultState.Accepted, $"Clicked at {(int)at.X},{(int)at.Y}; the window changed.", hit?.Node.Name)
            : new(ComputerResultState.Unconfirmed, "Unconfirmed: window event sent. Check with computer_snapshot.", hit?.Node.Name);
    }

    private async Task<ComputerActionResult> ScrollAsync(ComputerTarget target, ComputerAction action)
    {
        var window = Check(target, acting: true);
        var direction = action.Direction ?? ComputerDirection.Down;
        var word = direction.ToString().ToLowerInvariant();
        var point = (window.Bounds.CenterX, window.Bounds.CenterY);
        var before = Signature(target.Window, target.Cancellation);
        var sent = false;
        if (action.Ref is { } reference)
        {
            var element = Resolve(target, reference);
            point = (element.Bounds.CenterX, element.Bounds.CenterY);
            Check(target, acting: true);
            sent = driver.Scroll(element.Token, direction, action.Amount);
        }
        else if (PointFor(target, action, window) is { } asked) point = asked;
        if (!sent)
        {
            await FrontAsync(target).ConfigureAwait(false);
            Check(target, acting: true, input: true, point);
            driver.Wheel(point.Item1, point.Item2, direction, action.Amount);
        }
        return await ChangedAsync(before, target).ConfigureAwait(false)
            ? new(ComputerResultState.Accepted, $"Scrolled {word} {action.Amount} lines; the window changed.")
            : new(ComputerResultState.Unconfirmed, $"Unconfirmed: requested scroll {word} {action.Amount} lines.");
    }
}
