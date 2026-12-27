using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using D1V.Core.ComputerUse;
using Microsoft.Win32;

namespace D1V.Platform.ComputerUse;

/// <summary>Programs by name (App Paths, a few of Windows' own, Start menu shortcuts) and their identity.</summary>
internal static class InstalledApps
{
    private static readonly Dictionary<string, string> Builtin = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notepad"] = "notepad.exe", ["paint"] = "mspaint.exe", ["mspaint"] = "mspaint.exe",
        ["calculator"] = "calc.exe", ["calc"] = "calc.exe", ["snipping tool"] = "snippingtool.exe",
    };

    public static ComputerAppIdentity Identity(string path, bool own)
    {
        var file = Path.GetFileNameWithoutExtension(path);
        string? description = null, original = null;
        try
        {
            var version = FileVersionInfo.GetVersionInfo(path);
            description = string.IsNullOrWhiteSpace(version.FileDescription) ? version.ProductName : version.FileDescription;
            original = version.OriginalFilename?.Trim();
            // Localized resources name "Cmd.Exe.MUI".
            if (original?.EndsWith(".mui", StringComparison.OrdinalIgnoreCase) == true) original = original[..^4];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new(path, string.IsNullOrWhiteSpace(description) ? file : description.Trim(), original, own);
    }

    public static bool IsOwnPath(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("d1v.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("d1vd.exe", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Only names: a path would let a call start any file.</summary>
    public static ComputerInstalledApp? Find(string name)
    {
        var wanted = name.Trim();
        if (wanted.Length == 0 || wanted.IndexOfAny(['\\', '/', ':', '"', '*', '?']) >= 0) return null;
        var exe = wanted.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? wanted : wanted + ".exe";
        var path = AppPath(exe) ?? BuiltinPath(wanted) ?? Shortcut(wanted);
        return path is null ? null : new(Identity(path, IsOwnPath(path)));
    }

    private static string? AppPath(string exe)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
            var path = Environment.ExpandEnvironmentVariables((key?.GetValue(null) as string ?? "").Trim('"'));
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path)) return path;
        }
        return null;
    }

    private static string? BuiltinPath(string name)
    {
        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        if (!Builtin.TryGetValue(bare, out var file)) return null;
        var path = Path.Combine(Environment.SystemDirectory, file);
        return File.Exists(path) ? path : null;
    }

    private static string? Shortcut(string name)
    {
        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 };
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
        {
            var root = Environment.GetFolderPath(folder);
            if (!Directory.Exists(root)) continue;
            foreach (var link in Directory.EnumerateFiles(root, "*.lnk", options))
            {
                if (!Path.GetFileNameWithoutExtension(link).Equals(bare, StringComparison.OrdinalIgnoreCase)) continue;
                if (Target(link) is { } target && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(target)) return target;
            }
        }
        return null;
    }

    private static string? Target(string link)
    {
        try
        {
            var shell = (IShellLinkW)new ShellLink();
            ((IPersistFile)shell).Load(link, 0);
            var path = new StringBuilder(1024);
            shell.GetPath(path, path.Capacity, IntPtr.Zero, 0);
            Marshal.FinalReleaseComObject(shell);
            return path.Length > 0 ? path.ToString() : null;
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException) { return null; }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    /// <summary>Only the first method is used; the interface is declared up to it.</summary>
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int length, IntPtr findData, uint flags);
    }
}
