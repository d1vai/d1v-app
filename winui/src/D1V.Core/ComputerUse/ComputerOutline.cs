using System.Text;

namespace D1V.Core.ComputerUse;

/// <summary>A rectangle in physical screen pixels.</summary>
public readonly record struct ComputerRect(double X, double Y, double Width, double Height)
{
    public double CenterX => X + Width / 2;
    public double CenterY => Y + Height / 2;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public bool Contains(double x, double y) => x >= X && y >= Y && x < X + Width && y < Y + Height;
}

/// <summary>How a window maps to the screenshot the model sees.</summary>
public readonly record struct ComputerImageGeometry(ComputerRect WindowFrame, double Scale)
{
    public static ComputerImageGeometry For(ComputerRect frame, int maxSide = ComputerUseRules.MaxImageSide) =>
        new(frame, Math.Min(1, maxSide / Math.Max(Math.Max(frame.Width, frame.Height), 1)));

    public int ImageWidth => (int)Math.Round(WindowFrame.Width * Scale);
    public int ImageHeight => (int)Math.Round(WindowFrame.Height * Scale);

    /// <summary>A point in image pixels → screen pixels; null when outside the window.</summary>
    public (double X, double Y)? ScreenPoint(double x, double y)
    {
        var localX = x / Scale;
        var localY = y / Scale;
        if (localX < 0 || localY < 0 || localX > WindowFrame.Width || localY > WindowFrame.Height) return null;
        return (WindowFrame.X + localX, WindowFrame.Y + localY);
    }
}

/// <summary>
/// One accessibility element as read by the driver, before formatting. Roles are the Mac's names
/// (<see cref="ComputerRoles"/>), so both apps write the same outline.
/// </summary>
public sealed record ComputerNode
{
    public int Depth { get; init; }
    public required string Role { get; init; }
    public string? Subrole { get; init; }
    public string? Title { get; init; }
    public string? Value { get; init; }
    public string? Placeholder { get; init; }
    public bool Enabled { get; init; } = true;
    public bool Focused { get; init; }
    public bool Selected { get; init; }
    /// <summary>Set for elements the agent can act on.</summary>
    public string? Ref { get; init; }

    public bool IsSecure => Subrole == ComputerRoles.SecureSubrole || Role == ComputerRoles.SecureSubrole;

    public string RoleName
    {
        get
        {
            if (IsSecure) return "password field";
            var name = Role.StartsWith("AX", StringComparison.Ordinal) ? Role[2..] : Role;
            if (name == "StaticText") name = "Text";
            var words = new StringBuilder();
            foreach (var c in name)
            {
                if (char.IsUpper(c) && words.Length > 0) words.Append(' ');
                words.Append(c);
            }
            return words.ToString().ToLowerInvariant();
        }
    }

    /// <summary>Text that identifies the element, for <c>query</c> and the running label.</summary>
    public string? Name => new[] { Title, Placeholder }.Select(s => s?.Trim()).FirstOrDefault(s => !string.IsNullOrEmpty(s));

    /// <summary>Whether the element adds a line to the outline.</summary>
    public bool IsShown => Ref is not null
        || (ComputerRoles.Structural.Contains(Role) ? Name is not null : Name is not null || !string.IsNullOrEmpty(Value));
}

public static class ComputerRoles
{
    public const string SecureSubrole = "AXSecureTextField";

    /// <summary>Roles worth a ref: things a person clicks, types into or picks.</summary>
    public static readonly IReadOnlySet<string> Actionable = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXButton", "AXCheckBox", "AXRadioButton", "AXPopUpButton", "AXMenuButton", "AXTextField", "AXTextArea",
        "AXComboBox", "AXSlider", "AXLink", "AXTab", "AXRow", "AXCell", "AXMenuItem", "AXDisclosureTriangle",
        "AXIncrementor", "AXSearchField", "AXSwitch", "AXToggle", "AXColorWell", "AXDateField", "AXStepper",
        "AXSegmentedControl", "AXOutlineRow", "AXDockItem", "AXMenuBarItem",
    };

    /// <summary>Roles that only group others; without a name they add no line.</summary>
    public static readonly IReadOnlySet<string> Structural = new HashSet<string>(StringComparer.Ordinal)
    {
        "AXGroup", "AXSplitGroup", "AXScrollArea", "AXLayoutArea", "AXLayoutItem", "AXUnknown", "AXSplitter",
        "AXList", "AXOutline", "AXTable", "AXColumn", "AXBrowser", "AXRuler", "AXGrowArea", "AXMatte",
    };

    public static readonly IReadOnlySet<string> TextRoles = new HashSet<string>(StringComparer.Ordinal)
        { "AXTextField", "AXTextArea", "AXSearchField", "AXComboBox" };

    /// <summary>UI Automation control type ids (UIA_ControlTypeIds, 50000…) as the Mac's role names.</summary>
    public static string FromControlType(int controlType, bool multiline = false, bool editable = false, bool toggles = false, bool inMenuBar = false) =>
        controlType switch
        {
            50000 => toggles ? "AXSwitch" : "AXButton",            // Button
            50001 => "AXDateField",                                // Calendar
            50002 => "AXCheckBox",
            50003 => editable ? "AXComboBox" : "AXPopUpButton",    // ComboBox
            50004 => multiline ? "AXTextArea" : "AXTextField",     // Edit
            50005 => "AXLink",
            50006 => "AXImage",
            50007 or 50024 or 50029 => "AXRow",                    // ListItem, TreeItem, DataItem
            50008 => "AXList",
            50009 => "AXMenu",
            50010 => "AXMenuBar",
            50011 => inMenuBar ? "AXMenuBarItem" : "AXMenuItem",
            50012 => "AXProgressIndicator",
            50013 => "AXRadioButton",
            50014 => "AXScrollBar",
            50015 => "AXSlider",
            50016 => "AXIncrementor",                              // Spinner
            50018 => "AXTabGroup",
            50019 => "AXTab",
            50020 => "AXStaticText",
            50021 => "AXToolbar",
            50022 => "AXHelpTag",
            50023 => "AXOutline",                                  // Tree
            50027 => "AXSplitter",                                 // Thumb
            50028 or 50036 => "AXTable",                           // DataGrid, Table
            50030 => "AXTextArea",                                 // Document
            50031 => "AXMenuButton",                               // SplitButton
            50032 => "AXWindow",
            50035 => "AXColumn",                                   // HeaderItem
            50038 => "AXSplitter",                                 // Separator
            _ => "AXGroup",
        };
}

public static class ComputerOutline
{
    /// <summary>
    /// The outline text: a header, then one indented line per element worth showing. Password fields
    /// never show their value. Stops at <paramref name="budget"/> characters with a note.
    /// </summary>
    public static string Format(string app, string window, double width, double height, IReadOnlyList<ComputerNode> nodes,
        string? query = null, bool truncatedAtNodes = false, int budget = ComputerUseRules.OutlineBudget)
    {
        var lines = new List<string> { $"{app} — window “{window}” ({(int)width}×{(int)height} pt)" };
        IReadOnlyList<ComputerNode> kept;
        if (query?.Trim() is { Length: > 0 } wanted)
        {
            kept = Matching(nodes, wanted);
            lines.Add(kept.Count == 0 ? $"Nothing matches “{wanted}”." : $"Elements matching “{wanted}” and the path to them:");
        }
        else kept = nodes.Where(n => n.IsShown).ToArray();
        var used = lines.Sum(l => l.Length + 1);
        var shown = 0;
        foreach (var node in kept)
        {
            var line = Line(node);
            if (used + line.Length + 1 > budget)
            {
                lines.Add($"… {kept.Count - shown} more element(s) not shown; use `query` to find one.");
                break;
            }
            lines.Add(line);
            used += line.Length + 1;
            shown++;
        }
        if (truncatedAtNodes) lines.Add("… the window has more elements than were read; use `query` to find one.");
        return string.Join("\n", lines);
    }

    private static string Line(ComputerNode node)
    {
        var text = new StringBuilder(new string(' ', Math.Min(node.Depth, 24) * 2));
        if (node.Ref is not null) text.Append('[').Append(node.Ref).Append("] ");
        text.Append(node.RoleName);
        var limit = node.Role is "AXStaticText" or "AXTextArea" or "AXHeading" ? 1_000 : 160;
        var title = node.Title is null ? null : Clean(node.Title, limit);
        if (!string.IsNullOrEmpty(title)) text.Append(" “").Append(title).Append('”');
        if (!node.IsSecure && node.Value is not null)
        {
            var value = Clean(node.Value, limit);
            if (value.Length > 0 && value != title) text.Append(" = “").Append(value).Append('”');
        }
        if (node.Placeholder is not null && node.Title is null && Clean(node.Placeholder, limit) is { Length: > 0 } placeholder)
            text.Append(" (placeholder “").Append(placeholder).Append("”)");
        var states = new List<string>();
        if (!node.Enabled) states.Add("disabled");
        if (node.Focused) states.Add("focused");
        if (node.Selected) states.Add("selected");
        if (states.Count > 0) text.Append(" [").Append(string.Join(", ", states)).Append(']');
        return text.ToString();
    }

    private static string Clean(string text, int limit)
    {
        var flat = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return flat.Length > limit ? flat[..(limit - 1)] + "…" : flat;
    }

    /// <summary>Matching elements plus their ancestors, in tree order.</summary>
    private static List<ComputerNode> Matching(IReadOnlyList<ComputerNode> nodes, string query)
    {
        var keep = new SortedSet<int>();
        var path = new List<int>();
        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            while (path.Count > 0 && nodes[path[^1]].Depth >= node.Depth) path.RemoveAt(path.Count - 1);
            // A password field's value is never searched.
            var haystack = new[] { node.Title, node.IsSecure ? null : node.Value, node.Placeholder };
            if (haystack.Any(s => s?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))
            {
                keep.Add(index);
                foreach (var ancestor in path.Where(a => nodes[a].IsShown)) keep.Add(ancestor);
            }
            path.Add(index);
        }
        return keep.Select(i => nodes[i]).ToList();
    }

    /// <summary>A single contiguous replacement since the last outline (BackgroundPolicy.changes).</summary>
    public static string Changes(string? old, string current)
    {
        if (old is null) return current;
        var a = old.Split('\n');
        var b = current.Split('\n');
        if (a[0] != b[0]) return current;
        if (old == current) return $"{b[0]}\nUnchanged.";
        var start = 1;
        var end = 0;
        var count = Math.Min(a.Length, b.Length);
        while (start < count && a[start] == b[start]) start++;
        while (end < count - start && a[a.Length - 1 - end] == b[b.Length - 1 - end]) end++;
        var edits = a[start..(a.Length - end)].Select(l => "- " + l).Concat(b[start..(b.Length - end)].Select(l => "+ " + l));
        var patch = $"{b[0]}\nChanges at line {start + 1} (- old, + current):\n" + string.Join("\n", edits);
        return Encoding.UTF8.GetByteCount(patch) < Encoding.UTF8.GetByteCount(current) ? patch : current;
    }
}
