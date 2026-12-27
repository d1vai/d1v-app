using System.Diagnostics;
using System.Runtime.InteropServices;
using D1V.Core.ComputerUse;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using static D1V.Platform.ComputerUse.ComputerNative;

namespace D1V.Platform.ComputerUse;

// The UI Automation side. A token is the IUIAutomationElement with the facts cached when it was read.
public sealed partial class WindowsComputerDriver
{
    private IUIAutomation? _automation;
    private IUIAutomationCacheRequest? _cache;

    private IUIAutomation Automation => _automation ??= (IUIAutomation)new CUIAutomation8();

    private IUIAutomationCacheRequest Cache
    {
        get
        {
            if (_cache is not null) return _cache;
            var cache = Automation.CreateCacheRequest();
            foreach (var property in new[]
            {
                UIA_PROPERTY_ID.UIA_NamePropertyId, UIA_PROPERTY_ID.UIA_ControlTypePropertyId, UIA_PROPERTY_ID.UIA_IsPasswordPropertyId,
                UIA_PROPERTY_ID.UIA_IsEnabledPropertyId, UIA_PROPERTY_ID.UIA_HasKeyboardFocusPropertyId, UIA_PROPERTY_ID.UIA_BoundingRectanglePropertyId,
                UIA_PROPERTY_ID.UIA_ClassNamePropertyId, UIA_PROPERTY_ID.UIA_AutomationIdPropertyId, UIA_PROPERTY_ID.UIA_HelpTextPropertyId,
                UIA_PROPERTY_ID.UIA_FrameworkIdPropertyId, UIA_PROPERTY_ID.UIA_NativeWindowHandlePropertyId,
            }) cache.AddProperty(property);
            return _cache = cache;
        }
    }

    private static unsafe string Take(BSTR value)
    {
        if (value.Value == null) return "";
        var text = Marshal.PtrToStringBSTR((IntPtr)value.Value);
        Marshal.FreeBSTR((IntPtr)value.Value);
        return text;
    }

    private static unsafe string RuntimeId(IUIAutomationElement element)
    {
        var array = (IntPtr)element.GetRuntimeId();
        if (array == IntPtr.Zero) return "object:" + element.GetHashCode();
        try
        {
            if (SafeArrayGetUBound(array, 1, out var upper) != 0 || SafeArrayAccessData(array, out var data) != 0) return "object:" + element.GetHashCode();
            var parts = new int[upper + 1];
            Marshal.Copy(data, parts, 0, parts.Length);
            SafeArrayUnaccessData(array);
            return string.Join('.', parts);
        }
        finally { SafeArrayDestroy(array); }
    }

    private static T? Pattern<T>(IUIAutomationElement element, UIA_PATTERN_ID id) where T : class
    {
        try { return element.GetCurrentPattern(id) as T; }
        catch (COMException) { return null; }
    }

    /// <summary>One element with its cached facts as the portable record.</summary>
    private ComputerElement Read(IUIAutomationElement element, long window, int depth, bool inDialog, bool inMenuBar = false)
    {
        var type = (int)element.CachedControlType;
        var secure = element.CachedIsPassword;
        var name = Take(element.CachedName);
        var framework = Take(element.CachedFrameworkId);
        var value = (string?)null;
        var selected = false;
        var multiline = false;
        var editable = false;
        var toggles = false;
        // A password's value is never asked for.
        if (!secure)
        {
            if (Pattern<IUIAutomationTogglePattern>(element, UIA_PATTERN_ID.UIA_TogglePatternId) is { } toggle && type is 50000 or 50002)
            {
                toggles = true;
                value = toggle.CurrentToggleState == ToggleState.ToggleState_On ? "1" : "0";
            }
            else if (type is 50003 or 50004 or 50030 or 50015 or 50016 or 50029
                     && Pattern<IUIAutomationValuePattern>(element, UIA_PATTERN_ID.UIA_ValuePatternId) is { } held)
            {
                value = Take(held.CurrentValue);
                editable = !held.CurrentIsReadOnly;
                if (value.Length > 4_000) value = value[..4_000];
            }
        }
        if (type is 50007 or 50013 or 50019 or 50024 or 50029
            && Pattern<IUIAutomationSelectionItemPattern>(element, UIA_PATTERN_ID.UIA_SelectionItemPatternId) is { } item)
            selected = item.CurrentIsSelected;
        var rect = element.CachedBoundingRectangle;
        var bounds = new ComputerRect(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top);
        // An edit box taller than two lines of text takes several.
        if (type == 50004) multiline = bounds.Height > 60 * Math.Max(1, GetDpiForWindow((IntPtr)window) / 96.0);
        var role = ComputerRoles.FromControlType(type, multiline, editable, toggles, inMenuBar);
        if (role == "AXStaticText" && name.Length == 0) name = value ?? "";
        var node = new ComputerNode
        {
            Depth = depth,
            Role = role,
            Subrole = secure ? ComputerRoles.SecureSubrole : null,
            Title = name.Length == 0 ? null : name.Length > 4_000 ? name[..4_000] : name,
            Value = value,
            Enabled = element.CachedIsEnabled,
            Focused = element.CachedHasKeyboardFocus,
            Selected = selected,
        };
        return new ComputerElement(element, RuntimeId(element), window, node, bounds)
        {
            ClassName = Take(element.CachedClassName),
            AutomationId = Take(element.CachedAutomationId),
            Help = Take(element.CachedHelpText),
            InDialog = inDialog,
            IsWeb = framework is "Chrome" or "Gecko" or "Edge" or "InternetExplorer",
        };
    }

    private IUIAutomationElement? Child(IUIAutomationElement element, bool first = true)
    {
        var walker = Automation.ControlViewWalker;
        try
        {
            return first ? walker.GetFirstChildElementBuildCache(element, Cache) : walker.GetNextSiblingElementBuildCache(element, Cache);
        }
        catch (COMException) { return null; }
    }

    /// <summary>Depth-first, children in order, until the element or time budget is spent.</summary>
    private ComputerTree Walk(IUIAutomationElement root, long window, int maxNodes, TimeSpan budget, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var result = new List<ComputerElement>();
        var dialog = ClassName((IntPtr)window) == "#32770";
        var stack = new Stack<(IUIAutomationElement Element, int Depth, bool Menu)>();
        stack.Push((root, 0, false));
        while (stack.TryPop(out var next))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Count >= maxNodes || watch.Elapsed > budget) return new(result, true);
            var type = 0;
            try
            {
                type = (int)next.Element.CachedControlType;
                result.Add(Read(next.Element, window, next.Depth, dialog, next.Menu));
            }
            catch (COMException) { continue; }
            var children = new List<IUIAutomationElement>();
            for (var child = Child(next.Element); child is not null && children.Count < maxNodes; child = Child(child, first: false))
            {
                children.Add(child);
                if (watch.Elapsed > budget) break;
            }
            for (var i = children.Count - 1; i >= 0; i--) stack.Push((children[i], next.Depth + 1, type == 50010));
        }
        return new(result, false);
    }

    private IUIAutomationElement? Root(long window)
    {
        try { return Automation.ElementFromHandleBuildCache((HWND)(IntPtr)window, Cache); }
        catch (COMException) { return null; }
    }

    public ComputerTree ReadTree(long window, int maxNodes, TimeSpan budget, CancellationToken cancellationToken) =>
        Root(window) is { } root
            ? Walk(root, window, maxNodes, budget, cancellationToken)
            : throw ComputerUseException.Failed("The window cannot be read.");

    /// <summary>The top-level window an element is in: its nearest ancestor with a window handle.</summary>
    private long WindowOf(IUIAutomationElement element)
    {
        var current = element;
        for (var i = 0; i < 64 && current is not null; i++)
        {
            var handle = (IntPtr)current.CachedNativeWindowHandle;
            if (handle != IntPtr.Zero) return GetAncestor(handle, GA_ROOT);
            current = Automation.ControlViewWalker.GetParentElementBuildCache(current, Cache);
        }
        return 0;
    }

    private ComputerElement? Locate(IUIAutomationElement? element)
    {
        if (element is null) return null;
        var window = WindowOf(element);
        return window == 0 ? null : Read(element, window, 0, ClassName((IntPtr)window) == "#32770");
    }

    private static T? Gone<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception e) when (e is COMException or InvalidOperationException) { return null; }
    }

    public ComputerElement? Describe(object token) => Gone(() => Locate(((IUIAutomationElement)token).BuildUpdatedCache(Cache)));

    public ComputerElement? Focused() => Gone(() => Locate(Automation.GetFocusedElementBuildCache(Cache)));

    public ComputerElement? ElementAt(double x, double y) => Gone(() =>
    {
        var hit = Automation.ElementFromPointBuildCache(new System.Drawing.Point((int)x, (int)y), Cache);
        var current = hit;
        // The words in a button are not the button: take the nearest thing a person would click.
        for (var i = 0; i < 3 && current is not null; i++)
        {
            if (Locate(current) is { } element && (element.Node.IsSecure || ComputerRoles.Actionable.Contains(element.Node.Role))) return element;
            current = Automation.ControlViewWalker.GetParentElementBuildCache(current, Cache);
        }
        var plain = Locate(hit);
        return plain?.Node.Name is null ? null : plain;
    });

    public string? Value(object token)
    {
        var element = (IUIAutomationElement)token;
        return Gone(() =>
        {
            if (element.CurrentIsPassword) return null;
            if (Pattern<IUIAutomationTogglePattern>(element, UIA_PATTERN_ID.UIA_TogglePatternId) is { } toggle)
                return toggle.CurrentToggleState == ToggleState.ToggleState_On ? "1" : "0";
            if (Pattern<IUIAutomationValuePattern>(element, UIA_PATTERN_ID.UIA_ValuePatternId) is { } held) return Take(held.CurrentValue);
            return null;
        });
    }

    public string? SelectedText(object token)
    {
        var element = (IUIAutomationElement)token;
        return Gone(() =>
        {
            if (element.CurrentIsPassword || Pattern<IUIAutomationTextPattern>(element, UIA_PATTERN_ID.UIA_TextPatternId) is not { } pattern) return null;
            var ranges = pattern.GetSelection();
            var text = new System.Text.StringBuilder();
            for (var i = 0; i < ranges.Length && text.Length < 20_000; i++) text.Append(Take(ranges.GetElement(i).GetText(20_000)));
            return text.ToString();
        });
    }

    public bool Perform(object token, ComputerElementOperation operation)
    {
        var element = (IUIAutomationElement)token;
        try
        {
            switch (operation)
            {
                case ComputerElementOperation.Invoke when Pattern<IUIAutomationInvokePattern>(element, UIA_PATTERN_ID.UIA_InvokePatternId) is { } invoke:
                    invoke.Invoke();
                    return true;
                case ComputerElementOperation.Toggle when Pattern<IUIAutomationTogglePattern>(element, UIA_PATTERN_ID.UIA_TogglePatternId) is { } toggle:
                    toggle.Toggle();
                    return true;
                case ComputerElementOperation.Select when Pattern<IUIAutomationSelectionItemPattern>(element, UIA_PATTERN_ID.UIA_SelectionItemPatternId) is { } item:
                    item.Select();
                    return true;
                case ComputerElementOperation.ExpandCollapse
                    when Pattern<IUIAutomationExpandCollapsePattern>(element, UIA_PATTERN_ID.UIA_ExpandCollapsePatternId) is { } expand:
                    if (expand.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Expanded) expand.Collapse();
                    else expand.Expand();
                    return true;
                default:
                    return false;
            }
        }
        catch (COMException)
        {
            // A timeout may mean the app already acted: never a second event after this.
            throw ComputerUseException.Failed("Unconfirmed action. Check the window before retrying.");
        }
    }

    public bool SetFocus(object token)
    {
        try
        {
            var element = (IUIAutomationElement)token;
            element.SetFocus();
            return true;
        }
        catch (Exception e) when (e is COMException or InvalidOperationException) { return false; }
    }

    public unsafe bool SetValue(object token, string value)
    {
        var element = (IUIAutomationElement)token;
        try
        {
            if (element.CurrentIsPassword) return false;
            if (Pattern<IUIAutomationValuePattern>(element, UIA_PATTERN_ID.UIA_ValuePatternId) is { } held && !held.CurrentIsReadOnly)
            {
                var text = Marshal.StringToBSTR(value);
                try { held.SetValue(new BSTR((char*)text)); }
                finally { Marshal.FreeBSTR(text); }
                return true;
            }
            if (Pattern<IUIAutomationRangeValuePattern>(element, UIA_PATTERN_ID.UIA_RangeValuePatternId) is { } range
                && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number))
            {
                range.SetValue(number);
                return true;
            }
            return false;
        }
        catch (Exception e) when (e is COMException or ArgumentException) { return false; }
    }

    public bool Scroll(object token, ComputerDirection direction, int lines)
    {
        try
        {
            if (Pattern<IUIAutomationScrollPattern>((IUIAutomationElement)token, UIA_PATTERN_ID.UIA_ScrollPatternId) is not { } scroll) return false;
            var vertical = direction is ComputerDirection.Up or ComputerDirection.Down;
            if (!(bool)(vertical ? scroll.CurrentVerticallyScrollable : scroll.CurrentHorizontallyScrollable)) return false;
            var step = direction is ComputerDirection.Down or ComputerDirection.Right ? ScrollAmount.ScrollAmount_SmallIncrement : ScrollAmount.ScrollAmount_SmallDecrement;
            for (var i = 0; i < lines; i++)
                scroll.Scroll(vertical ? ScrollAmount.ScrollAmount_NoAmount : step, vertical ? step : ScrollAmount.ScrollAmount_NoAmount);
            return true;
        }
        catch (Exception e) when (e is COMException or InvalidOperationException) { return false; }
    }

    public IReadOnlyList<ComputerElement> MenuBar(long window)
    {
        var tree = ReadTree(window, 600, TimeSpan.FromMilliseconds(800), CancellationToken.None).Elements;
        for (var i = 0; i < tree.Count; i++)
        {
            // The title bar's own "System" menu is not the app's.
            if (tree[i].Node.Role != "AXMenuBar" || tree[i].AutomationId is "SystemMenuBar") continue;
            return tree.Skip(i + 1).TakeWhile(e => e.Node.Depth > tree[i].Node.Depth)
                .Where(e => e.Node.Depth == tree[i].Node.Depth + 1 && e.Node.Role is "AXMenuBarItem" or "AXMenuItem").ToList();
        }
        return [];
    }

    public IReadOnlyList<ComputerElement> Expand(object token)
    {
        var element = (IUIAutomationElement)token;
        if (Pattern<IUIAutomationExpandCollapsePattern>(element, UIA_PATTERN_ID.UIA_ExpandCollapsePatternId) is { } pattern) pattern.Expand();
        else if (!Perform(token, ComputerElementOperation.Invoke)) return [];
        var owner = Describe(token);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            Thread.Sleep(60);
            var items = Items(element, owner?.Window ?? 0);
            if (items.Count > 0) return items;
        }
        return [];
    }

    /// <summary>Items under the opened element, else in a popup window the same program put up.</summary>
    private List<ComputerElement> Items(IUIAutomationElement element, long window)
    {
        List<ComputerElement> Find(IUIAutomationElement root, long at) =>
            Walk(root, at, 400, TimeSpan.FromMilliseconds(300), CancellationToken.None).Elements.Skip(1)
                .Where(e => e.Node.Role is "AXMenuItem" or "AXRow").ToList();
        var items = Gone(() => Find(element.BuildUpdatedCache(Cache), window)) ?? [];
        if (items.Count > 0 || window == 0 || GetWindowThreadProcessId((IntPtr)window, out var pid) == 0) return items;
        EnumWindows((hwnd, _) =>
        {
            if (hwnd != (IntPtr)window && IsWindowVisible(hwnd) && GetWindowThreadProcessId(hwnd, out var other) != 0 && other == pid
                && ClassName(hwnd) is "#32768" or "Microsoft.UI.Content.PopupWindowSiteBridge" or "ComboLBox" or "Xaml_WindowedPopupClass"
                && Root(hwnd) is { } popup)
                items.AddRange(Find(popup, hwnd));
            return true;
        }, IntPtr.Zero);
        return items;
    }

    public void Collapse(object token)
    {
        try
        {
            Pattern<IUIAutomationExpandCollapsePattern>((IUIAutomationElement)token, UIA_PATTERN_ID.UIA_ExpandCollapsePatternId)?.Collapse();
        }
        catch (Exception e) when (e is COMException or InvalidOperationException) { }
    }
}
