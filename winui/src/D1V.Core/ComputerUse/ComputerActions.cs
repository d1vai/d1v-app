using System.Globalization;
using D1V.Core.Json;
using D1V.Core.Localization;

namespace D1V.Core.ComputerUse;

public enum ComputerErrorKind { Invalid, Refused, Failed }

public sealed class ComputerUseException(ComputerErrorKind kind, string message) : Exception(message)
{
    public ComputerErrorKind Kind { get; } = kind;
    public static ComputerUseException Invalid(string message) => new(ComputerErrorKind.Invalid, message);
    public static ComputerUseException Refused(string message) => new(ComputerErrorKind.Refused, message);
    public static ComputerUseException Failed(string message) => new(ComputerErrorKind.Failed, message);
}

/// <summary>A step the user has to allow before it runs (ConfirmationRequired on the Mac).</summary>
public sealed class ComputerConfirmationRequired(string action, string identity) : Exception(action)
{
    public string Action { get; } = action;
    public string Identity { get; } = identity;
}

public enum ComputerActionKind { Click, DoubleClick, RightClick, Type, SetValue, Copy, Press, Scroll, Menu, Launch, Wait }

public enum ComputerDirection { Up, Down, Left, Right }

/// <summary>One step of <c>computer_act</c>.</summary>
public sealed record ComputerAction
{
    public static readonly IReadOnlyList<string> KindNames =
        ["click", "double_click", "right_click", "type", "set_value", "copy", "press", "scroll", "menu", "launch", "wait"];

    public ComputerActionKind Kind { get; init; }
    public string? Ref { get; init; }
    public (double X, double Y)? Point { get; init; }
    public string? Text { get; init; }
    public ComputerKeyChord? Keys { get; init; }
    public ComputerDirection? Direction { get; init; }
    public int Amount { get; init; } = 5;
    public IReadOnlyList<string> Menu { get; init; } = [];
    public int Milliseconds { get; init; } = 500;

    /// <summary>Whether the action changes the app (not waiting or copying).</summary>
    public bool Acts => Kind is not (ComputerActionKind.Wait or ComputerActionKind.Copy);

    /// <summary>The actions of one call: <c>actions</c>, or the top-level fields as one action.</summary>
    public static IReadOnlyList<ComputerAction> Parse(JsonValue arguments)
    {
        if (arguments["actions"]?.ArrayValue is not { } list) return [From(arguments)];
        if (list.Count == 0) throw ComputerUseException.Invalid("`actions` is empty.");
        if (list.Count > ComputerUseRules.MaxActions)
            throw ComputerUseException.Invalid($"At most {ComputerUseRules.MaxActions} actions per call.");
        return list.Select((item, index) =>
        {
            try { return From(item); }
            catch (ComputerUseException e) when (e.Kind == ComputerErrorKind.Invalid)
            {
                throw ComputerUseException.Invalid($"Action {index + 1}: {e.Message}");
            }
        }).ToArray();
    }

    private static double? Number(JsonValue? value) =>
        value?.DoubleValue ?? (double.TryParse(value?.StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null);

    public static ComputerAction From(JsonValue json)
    {
        var name = json["action"]?.StringValue
            ?? throw ComputerUseException.Invalid($"Give `action` ({string.Join(", ", KindNames)}).");
        var index = KindNames.ToList().IndexOf(name);
        if (index < 0) throw ComputerUseException.Invalid($"Unknown action \"{name}\".");
        var kind = (ComputerActionKind)index;
        var reference = json["ref"]?.StringValue;
        var x = Number(json["x"]);
        var y = Number(json["y"]);
        var action = new ComputerAction
        {
            Kind = kind,
            Ref = string.IsNullOrEmpty(reference) ? null : reference,
            Point = x is { } px && y is { } py && double.IsFinite(px) && double.IsFinite(py) ? (px, py) : null,
            Text = json["text"]?.StringValue,
            Amount = (int)Math.Clamp(Number(json["amount"]) ?? 5, 1, 50),
            Menu = json["menu"]?.ArrayValue?.Select(v => v.StringValue).OfType<string>().ToArray() ?? [],
            Milliseconds = (int)Math.Clamp(Number(json["ms"]) ?? 500, 0, 5_000),
        };
        switch (kind)
        {
            case ComputerActionKind.Click or ComputerActionKind.DoubleClick or ComputerActionKind.RightClick:
                if (action.Ref is null && action.Point is null) throw ComputerUseException.Invalid($"{name} needs `ref` or `x` and `y`.");
                break;
            case ComputerActionKind.Type:
                if (string.IsNullOrEmpty(action.Text)) throw ComputerUseException.Invalid("type needs `text`.");
                break;
            case ComputerActionKind.SetValue:
                if (action.Ref is null || action.Text is null) throw ComputerUseException.Invalid("set_value needs `ref` and `text`.");
                break;
            case ComputerActionKind.Press:
                var raw = json["keys"]?.StringValue ?? throw ComputerUseException.Invalid("press needs `keys`, like \"ctrl+s\".");
                action = action with { Keys = ComputerKeyChord.Parse(raw) };
                break;
            case ComputerActionKind.Scroll:
                var direction = (json["direction"]?.StringValue ?? "down") switch
                {
                    "up" => ComputerDirection.Up,
                    "down" => ComputerDirection.Down,
                    "left" => ComputerDirection.Left,
                    "right" => ComputerDirection.Right,
                    _ => throw ComputerUseException.Invalid("direction must be up, down, left or right."),
                };
                action = action with { Direction = direction };
                break;
            case ComputerActionKind.Menu:
                if (action.Menu.Count == 0) throw ComputerUseException.Invalid("menu needs `menu`, a path like [\"File\", \"Save\"].");
                break;
        }
        return action;
    }

    /// <summary>What the user sees while it runs: "Clicking “Save”", "Typing “hello”".</summary>
    public string Label(string? target)
    {
        var name = target is null ? null : $"“{target}”";
        return Kind switch
        {
            ComputerActionKind.Click => name is null ? L.T("Clicking") : L.T("Clicking {0}", name),
            ComputerActionKind.DoubleClick => name is null ? L.T("Double-clicking") : L.T("Double-clicking {0}", name),
            ComputerActionKind.RightClick => L.T("Right-clicking"),
            ComputerActionKind.Type or ComputerActionKind.SetValue => L.T("Typing “{0}”", Preview(Text ?? "")),
            ComputerActionKind.Press => L.T("Pressing {0}", Keys?.Display ?? ""),
            ComputerActionKind.Scroll => L.T("Scrolling"),
            ComputerActionKind.Menu => L.T("Choosing {0}", string.Join(" › ", Menu)),
            ComputerActionKind.Copy => L.T("Copying the selection"),
            ComputerActionKind.Launch => L.T("Opening the app"),
            _ => L.T("Waiting"),
        };
    }

    public static string Preview(string text, int limit = 24)
    {
        var flat = text.Replace('\n', ' ').Replace('\r', ' ');
        return flat.Length > limit ? flat[..(limit - 1)] + "…" : flat;
    }
}

[Flags]
public enum ComputerModifiers { None = 0, Control = 1, Shift = 2, Alt = 4 }

/// <summary>
/// A key with modifiers, parsed from "ctrl+shift+n", "return", "Escape". "cmd" (and the Mac's other
/// names for it) means Ctrl. There is deliberately no name for the Windows key.
/// </summary>
public sealed record ComputerKeyChord(ushort VirtualKey, ComputerModifiers Modifiers, string Display, char? Character)
{
    public const ushort Backspace = 0x08, Tab = 0x09, Return = 0x0D, Escape = 0x1B, Space = 0x20,
        PageUp = 0x21, PageDown = 0x22, End = 0x23, Home = 0x24, Left = 0x25, Up = 0x26, Right = 0x27, Down = 0x28,
        Delete = 0x2E, F1 = 0x70, F4 = 0x73;

    private static readonly IReadOnlyDictionary<string, ushort> Codes = BuildCodes();

    private static Dictionary<string, ushort> BuildCodes()
    {
        var codes = new Dictionary<string, ushort>(StringComparer.Ordinal)
        {
            ["="] = 0xBB, ["-"] = 0xBD, ["]"] = 0xDD, ["["] = 0xDB, ["'"] = 0xDE, [";"] = 0xBA, ["\\"] = 0xDC,
            [","] = 0xBC, ["/"] = 0xBF, ["."] = 0xBE, ["`"] = 0xC0,
            ["return"] = Return, ["enter"] = Return, ["tab"] = Tab, ["space"] = Space, ["delete"] = Backspace,
            ["backspace"] = Backspace, ["escape"] = Escape, ["esc"] = Escape, ["forwarddelete"] = Delete,
            ["home"] = Home, ["end"] = End, ["pageup"] = PageUp, ["pagedown"] = PageDown,
            ["left"] = Left, ["right"] = Right, ["down"] = Down, ["up"] = Up,
            ["arrowleft"] = Left, ["arrowright"] = Right, ["arrowdown"] = Down, ["arrowup"] = Up,
        };
        for (var c = 'a'; c <= 'z'; c++) codes[c.ToString()] = (ushort)char.ToUpperInvariant(c);
        for (var c = '0'; c <= '9'; c++) codes[c.ToString()] = c;
        for (var i = 1; i <= 12; i++) codes["f" + i] = (ushort)(F1 + i - 1);
        return codes;
    }

    public static ComputerKeyChord Parse(string raw)
    {
        var parts = raw.ToLowerInvariant().Split(['+', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || raw.TrimEnd().EndsWith('+')) throw ComputerUseException.Invalid($"No key in \"{raw}\".");
        var modifiers = ComputerModifiers.None;
        foreach (var modifier in parts[..^1])
        {
            modifiers |= modifier switch
            {
                "cmd" or "command" or "meta" or "super" or "⌘" or "ctrl" or "control" or "⌃" => ComputerModifiers.Control,
                "shift" or "⇧" => ComputerModifiers.Shift,
                "alt" or "option" or "opt" or "⌥" => ComputerModifiers.Alt,
                _ => throw ComputerUseException.Invalid($"Unknown modifier \"{modifier}\" in \"{raw}\"."),
            };
        }
        var key = parts[^1];
        if (!Codes.TryGetValue(key, out var code)) throw ComputerUseException.Invalid($"Unknown key \"{key}\" in \"{raw}\".");
        var display = (modifiers.HasFlag(ComputerModifiers.Control) ? "Ctrl+" : "") + (modifiers.HasFlag(ComputerModifiers.Alt) ? "Alt+" : "")
            + (modifiers.HasFlag(ComputerModifiers.Shift) ? "Shift+" : "") + (key.Length == 1 ? key.ToUpperInvariant() : char.ToUpperInvariant(key[0]) + key[1..]);
        return new(code, modifiers, display, key.Length == 1 ? key[0] : null);
    }

    /// <summary>Shortcuts that act on Windows rather than on the app: never sent.</summary>
    public bool LeavesTheApp
    {
        get
        {
            var alt = Modifiers.HasFlag(ComputerModifiers.Alt);
            var control = Modifiers.HasFlag(ComputerModifiers.Control);
            return (alt && VirtualKey is Tab or Escape or Space) || (control && VirtualKey == Escape)
                || (control && alt && VirtualKey is Delete or Backspace);
        }
    }
}
