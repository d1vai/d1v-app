using System.Text.RegularExpressions;

namespace D1V.Core.ComputerUse;

/// <summary>Which program a window belongs to.</summary>
/// <param name="ExePath">Full path of the program, or empty when Windows would not say.</param>
/// <param name="Name">What the user calls it.</param>
/// <param name="OriginalName">The file name in the program's version resource: a renamed copy keeps it.</param>
/// <param name="IsOwn">D1V itself or one of its processes.</param>
public sealed record ComputerAppIdentity(string ExePath, string Name, string? OriginalName = null, bool IsOwn = false)
{
    /// <summary>The program's file name ("notepad.exe"): the Windows counterpart of a bundle id.</summary>
    public string ExeName => ExePath[(ExePath.LastIndexOfAny(['\\', '/']) + 1)..].ToLowerInvariant();

    /// <summary>
    /// What a grant is for. Programs in folders only Windows and the Store write to are granted by
    /// name (their paths change with updates, and launch stubs differ); any other by full path, so
    /// another program with the same file name is not covered.
    /// </summary>
    public string GrantKey
    {
        get
        {
            var path = ExePath.Replace('/', '\\').ToLowerInvariant();
            var protectedPath = path.Contains(@":\windows\", StringComparison.Ordinal) && !path.Contains(@"\temp\", StringComparison.Ordinal)
                || path.Contains(@":\program files\windowsapps\", StringComparison.Ordinal);
            return protectedPath ? "system:" + ExeName : path;
        }
    }
}

/// <summary>A top-level window as the driver sees it right now.</summary>
public sealed record ComputerWindow(long Handle, int ProcessId, string Title, string ClassName, ComputerRect Bounds, ComputerAppIdentity App)
{
    /// <summary>Runs at a higher integrity level than D1V (or Windows would not say).</summary>
    public bool IsElevated { get; init; }
    public bool IsMinimized { get; init; }
    /// <summary>Physical pixels per effective pixel.</summary>
    public double Scale { get; init; } = 1;
}

public enum ComputerAccess { Allowed, ReadOnly, Blocked }

/// <summary>What the agent may do in an app or window.</summary>
public readonly record struct ComputerAppPolicy(ComputerAccess Access, string Reason = "")
{
    public static readonly ComputerAppPolicy Allowed = new(ComputerAccess.Allowed);
    private static ComputerAppPolicy Blocked(string reason) => new(ComputerAccess.Blocked, reason);
    private static ComputerAppPolicy ReadOnly(string reason) => new(ComputerAccess.ReadOnly, reason);

    private const string Own = "D1V does not operate itself.";
    private const string Terminal = "Terminals are not operated through computer use; run commands with the shell tool.";
    private const string Secret = "Password managers and Credential Manager are never operated by the agent.";
    private const string SystemPrompt = "System security and sign-in prompts are left to the user.";
    private const string SystemTool = "Windows administration tools can run commands and change system security; they are left to the user.";

    private static HashSet<string> Set(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> OwnPrograms = Set("d1v.exe", "d1vd.exe");

    private static readonly HashSet<string> Terminals = Set(
        "cmd.exe", "powershell.exe", "powershell_ise.exe", "pwsh.exe", "windowsterminal.exe", "wt.exe", "conhost.exe",
        "openconsole.exe", "bash.exe", "sh.exe", "zsh.exe", "wsl.exe", "wslhost.exe", "ubuntu.exe", "debian.exe",
        "git-bash.exe", "mintty.exe", "alacritty.exe", "wezterm.exe", "wezterm-gui.exe", "kitty.exe", "hyper.exe",
        "warp.exe", "tabby.exe", "rio.exe", "ghostty.exe", "putty.exe", "kitty_portable.exe", "conemu.exe", "conemu64.exe",
        "cmder.exe", "fluentterminal.app.exe", "securecrt.exe", "xshell.exe", "mobaxterm.exe", "termius.exe", "ssh.exe",
        "wscript.exe", "cscript.exe", "mshta.exe");

    private static readonly HashSet<string> Secrets = Set(
        "1password.exe", "bitwarden.exe", "lastpass.exe", "dashlane.exe", "keepass.exe", "keepassxc.exe", "enpass.exe",
        "nordpass.exe", "protonpass.exe", "proton pass.exe", "roboform.exe", "identities.exe", "keeperpasswordmanager.exe",
        "credentialuibroker.exe", "credwiz.exe", "certmgr.exe");

    private static readonly HashSet<string> SystemPrompts = Set(
        "consent.exe", "logonui.exe", "lockapp.exe", "winlogon.exe", "smartscreen.exe", "securityhealthhost.exe",
        "sechealthui.exe", "securityhealthui.exe", "useraccountcontrolsettings.exe", "systemsettingsadminflows.exe",
        "shellexperiencehost.exe", "startmenuexperiencehost.exe", "searchhost.exe", "searchapp.exe", "textinputhost.exe",
        "applicationframehost.exe");

    private static readonly HashSet<string> SystemTools = Set(
        "regedit.exe", "reg.exe", "taskmgr.exe", "mmc.exe", "msiexec.exe", "msconfig.exe", "gpedit.exe", "rundll32.exe",
        "schtasks.exe", "perfmon.exe", "resmon.exe", "processhacker.exe", "systeminformer.exe", "procexp.exe", "procexp64.exe");

    private static readonly HashSet<string> Chromium = Set("chrome.exe", "chromium.exe");

    private static readonly HashSet<string> Browsers = Set(
        "msedge.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe", "arc.exe", "zen.exe", "iexplore.exe",
        "librewolf.exe", "waterfox.exe", "tor.exe", "browser.exe", "360se.exe", "360chrome.exe", "qqbrowser.exe", "sogouexplorer.exe");

    /// <summary>Editors with a built-in terminal or debugger console: typing there would run commands.</summary>
    private static readonly HashSet<string> Editors = Set(
        "code.exe", "code - insiders.exe", "vscodium.exe", "cursor.exe", "windsurf.exe", "zed.exe", "trae.exe", "devenv.exe",
        "idea64.exe", "pycharm64.exe", "webstorm64.exe", "clion64.exe", "goland64.exe", "rider64.exe", "rubymine64.exe",
        "phpstorm64.exe", "datagrip64.exe", "rustrover64.exe", "studio64.exe", "eclipse.exe", "netbeans64.exe",
        "sublime_text.exe", "notepad++.exe", "python.exe", "pythonw.exe", "node.exe", "rstudio.exe", "matlab.exe");

    private static readonly HashSet<string> Remote = Set(
        "mstsc.exe", "msrdc.exe", "vmconnect.exe", "vmware.exe", "virtualboxvm.exe", "teamviewer.exe", "anydesk.exe",
        "rustdesk.exe", "windows365.exe", "windowssandbox.exe", "windowssandboxclient.exe", "windowssandboxremotesession.exe");

    public static ComputerAppPolicy Of(ComputerAppIdentity app)
    {
        if (app.IsOwn) return Blocked(Own);
        if (app.ExePath.Length == 0) return Blocked("Windows would not say which program this is.");
        var names = new[] { app.ExeName, app.OriginalName?.ToLowerInvariant() ?? "" };
        bool In(HashSet<string> set) => names.Any(set.Contains);
        if (In(OwnPrograms)) return Blocked(Own);
        if (In(Terminals)) return Blocked(Terminal);
        if (In(Secrets) || app.ExeName.StartsWith("1password", StringComparison.Ordinal)) return Blocked(Secret);
        if (In(SystemPrompts) || app.ExeName.EndsWith(".scr", StringComparison.Ordinal)) return Blocked(SystemPrompt);
        if (In(SystemTools)) return Blocked(SystemTool);
        if (In(Chromium)) return ReadOnly("Use the chrome_* tools for web pages in Chrome; they keep the user's site permissions.");
        if (In(Browsers)) return ReadOnly("Browsers are only read here; ask the user to open the page in Chrome with the D1V extension.");
        if (In(Editors)) return ReadOnly("Code editors have built-in terminals; edit files with the file tools and run commands with the shell tool.");
        if (app.ExeName == "explorer.exe") return ReadOnly("File Explorer's address bar and the Run box run commands; use the shell tool for files.");
        if (app.ExeName is "systemsettings.exe" or "control.exe") return ReadOnly("Windows settings are changed by the user.");
        if (In(Remote)) return ReadOnly("Remote desktops and virtual machines are only read: input there would bypass this PC's rules.");
        return Allowed;
    }

    /// <summary>The app's rule plus what this particular window is.</summary>
    public static ComputerAppPolicy Of(ComputerWindow window)
    {
        var app = Of(window.App);
        if (app.Access == ComputerAccess.Blocked) return app;
        if (window.ClassName is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS" or "PseudoConsoleWindow" or "VirtualConsoleClass" or "mintty")
            return Blocked(Terminal);
        if (window.ClassName is "Credential Dialog Xaml Host" or "Shell_SystemDialogProxy") return Blocked(SystemPrompt);
        if (window.IsElevated) return Blocked("This window runs as administrator; D1V never operates elevated windows.");
        return app;
    }
}

public static class ComputerElementRules
{
    public const string PasswordField = "That is a password field; the user types passwords themselves.";

    /// <summary>
    /// Why an element must not take text or keys even inside an allowed app: a password, a box that
    /// runs what is typed into it, or a terminal embedded in the app.
    /// </summary>
    public static string? RefuseInput(ComputerElement element)
    {
        if (element.Node.IsSecure) return PasswordField;
        var className = element.ClassName ?? "";
        var name = element.Node.Title ?? "";
        if (className.Contains("TermControl", StringComparison.OrdinalIgnoreCase) || className.Contains("xterm", StringComparison.OrdinalIgnoreCase)
            || className.Contains("ConsoleWindow", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Terminal input", StringComparison.OrdinalIgnoreCase))
            return "That is a terminal; run commands with the shell tool.";
        // The address bar of a file dialog runs a typed program name.
        if (element.InDialog && (element.AutomationId == "41477" || element.ClassName == "Address Band Root" || name is "Address" or "地址"))
            return "A file dialog's address bar runs what is typed into it; type the path into the File name box instead.";
        return null;
    }

    private static readonly Regex Sensitive = new(
        @"(?i)\b(send|submit|publish|delete|trash|erase|remove|purchase|buy|pay|transfer|checkout|subscribe|confirm payment)\b|\b(place|confirm|complete)( your| my| the)? order\b|\border now\b|\bpost( now| comment| reply)?$|发送|提交|发布|删除|废纸篓|清空|移除|支付|付款|购买|下单|转账|订阅|回收站|卸载|\buninstall\b",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Words on a button, link or menu item that send, delete or pay.</summary>
    public static bool IsSensitive(string label) => Sensitive.IsMatch(label);
}
