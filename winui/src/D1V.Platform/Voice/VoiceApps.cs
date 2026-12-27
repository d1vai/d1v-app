using System.Runtime.InteropServices;
using D1V.Core.Voice;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace D1V.Platform.Voice;

/// <summary>The installed apps: Start menu shortcuts and packaged apps.</summary>
public static class VoiceApps
{
    public static async Task<VoiceAppIndex> ScanAsync() => await Task.Run(async () =>
    {
        var apps = new List<(VoiceApp, IReadOnlyList<string>)>
        {
            (new VoiceApp("File Explorer", "explorer", "explorer.exe"), ["File Explorer", "文件资源管理器", "explorer"]),
            (new VoiceApp("Settings", "settings", "ms-settings:"), ["Settings", "设置"]),
        };
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var folder in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs })
        {
            var root = Environment.GetFolderPath(folder);
            if (root.Length == 0 || !Directory.Exists(root)) continue;
            foreach (var shortcut in Directory.EnumerateFiles(root, "*.lnk", options))
            {
                var name = Path.GetFileNameWithoutExtension(shortcut);
                // "Uninstall WeChat" must not be what "WeChat" opens.
                if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) || name.Contains("卸载")) continue;
                apps.Add((new VoiceApp(name, name, shortcut), [name]));
            }
        }
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser(""))
            {
                try
                {
                    if (package.IsFramework || package.IsResourcePackage) continue;
                    foreach (var entry in await package.GetAppListEntriesAsync())
                    {
                        var name = entry.DisplayInfo.DisplayName;
                        if (name.Length > 0 && !name.StartsWith("ms-resource:", StringComparison.Ordinal))
                            apps.Add((new VoiceApp(name, entry.AppUserModelId, @"shell:AppsFolder\" + entry.AppUserModelId), [name]));
                    }
                }
                catch (Exception e) when (e is COMException or FileNotFoundException or UnauthorizedAccessException or ArgumentException) { }
            }
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException) { }
        return new VoiceAppIndex(apps);
    });

    /// <summary>The app that opens web pages, among the installed ones.</summary>
    public static VoiceApp? DefaultBrowser(VoiceAppIndex index)
    {
        string? id = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            id = key?.GetValue("ProgId") as string;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        var name = id switch
        {
            { } chrome when chrome.StartsWith("Chrome", StringComparison.OrdinalIgnoreCase) => "Google Chrome",
            { } firefox when firefox.StartsWith("Firefox", StringComparison.OrdinalIgnoreCase) => "Firefox",
            { } brave when brave.StartsWith("Brave", StringComparison.OrdinalIgnoreCase) => "Brave",
            _ => "Microsoft Edge",
        };
        return index.Find(name);
    }
}
