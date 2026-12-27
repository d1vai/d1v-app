using System.Text;

namespace D1V.Core.Android;

/// <summary>What a PC needs before an Android device can be shown, in the order it is installed (AndroidSDK.swift).</summary>
public enum AndroidComponent { PlatformTools, Emulator, SystemImage, Device }

/// <summary>
/// The Android SDK on this PC. D1V uses the one that is there, whoever installed it.
/// </summary>
public sealed record AndroidSdk(string Root, string DevicesFolder)
{
    public const string FolderKey = "android.sdk.folder";
    public const string Abi = "x86_64";

    public string Adb => Path.Combine(Root, "platform-tools", "adb.exe");
    public string Emulator => Path.Combine(Root, "emulator", "emulator.exe");

    /// <summary>Where Android Studio puts it, and so where D1V installs it when there is none.</summary>
    public static string DefaultRoot(string localAppData) => Path.Combine(localAppData, "Android", "Sdk");

    public static string DefaultDevicesFolder(Func<string, string?> environment, string profile)
    {
        if (environment("ANDROID_AVD_HOME") is { Length: > 0 } avd) return avd;
        if (environment("ANDROID_USER_HOME") is { Length: > 0 } user) return Path.Combine(user, "avd");
        return Path.Combine(profile, ".android", "avd");
    }

    /// <summary>The folders looked in, the most specific first.</summary>
    public static IReadOnlyList<string> Candidates(string? chosen, Func<string, string?> environment, string localAppData)
    {
        var paths = new[] { chosen, environment("ANDROID_HOME"), environment("ANDROID_SDK_ROOT"), DefaultRoot(localAppData) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (seen.Add(full)) result.Add(full);
        }
        return result;
    }

    /// <summary>
    /// The most complete SDK found: a folder with only <c>adb</c> must not hide one that can run a
    /// device. Null when there is none at all.
    /// </summary>
    public static AndroidSdk? Locate(IEnumerable<string> folders, string devicesFolder) => folders
        .Select((folder, order) => (Sdk: new AndroidSdk(folder, devicesFolder), order))
        .Select(f => (f.Sdk, f.order, missing: f.Sdk.Missing()))
        .Where(f => !(f.missing.Contains(AndroidComponent.PlatformTools) && f.missing.Contains(AndroidComponent.Emulator)
                      && f.missing.Contains(AndroidComponent.SystemImage)))
        .OrderBy(f => f.missing.Count).ThenBy(f => f.order)
        .Select(f => f.Sdk).FirstOrDefault();

    public IReadOnlySet<AndroidComponent> Missing()
    {
        var result = new HashSet<AndroidComponent>();
        if (!File.Exists(Adb)) result.Add(AndroidComponent.PlatformTools);
        if (!File.Exists(Emulator)) result.Add(AndroidComponent.Emulator);
        if (Images().Count == 0) result.Add(AndroidComponent.SystemImage);
        if (Devices().Count == 0) result.Add(AndroidComponent.Device);
        return result;
    }

    /// <summary>The images this PC's processor can run, as paths below <see cref="Root"/>, the newest Android last.</summary>
    public IReadOnlyList<string> Images()
    {
        var result = new List<string>();
        var basis = Path.Combine(Root, "system-images");
        foreach (var version in Folders(basis))
            foreach (var kind in Folders(Path.Combine(basis, version)))
                if (File.Exists(Path.Combine(basis, version, kind, Abi, "system.img")))
                    result.Add($"system-images/{version}/{kind}/{Abi}");
        result.Sort(NaturalCompare);
        return result;
    }

    /// <summary>Names of the virtual devices whose image is still there.</summary>
    public IReadOnlyList<string> Devices()
    {
        var result = new List<string>();
        string[] entries;
        try { entries = Directory.Exists(DevicesFolder) ? Directory.GetFiles(DevicesFolder, "*.ini") : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return result; }
        foreach (var entry in entries)
        {
            if (Settings(entry) is not { } settings) continue;
            var name = Path.GetFileNameWithoutExtension(entry);
            var folder = settings.GetValueOrDefault("path");
            if (folder is null || !Directory.Exists(folder)) folder = Path.Combine(DevicesFolder, name + ".avd");
            if (Settings(Path.Combine(folder, "config.ini"))?.GetValueOrDefault("image.sysdir.1") is not { Length: > 0 } image) continue;
            if (Directory.Exists(Path.Combine(Root, image.Replace('\\', '/')))) result.Add(name);
        }
        result.Sort(NaturalCompare);
        return result;
    }

    /// <summary>The <c>key=value</c> lines of an .ini file; null when it cannot be read.</summary>
    public static IReadOnlyDictionary<string, string>? Settings(string file)
    {
        string[] lines;
        try
        {
            if (!File.Exists(file)) return null;
            lines = File.ReadAllLines(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var split = line.IndexOf('=');
            if (split >= 0) result[line[..split].Trim()] = line[(split + 1)..].Trim();
        }
        return result;
    }

    /// <summary>Creates a phone (D1V_Phone, D1V_Phone_2 …) on the newest phone image and returns its name.</summary>
    public string CreateDevice()
    {
        var images = Images();
        // Wear, TV and car images do not suit a phone.
        var image = images.LastOrDefault(path => path.Split('/')[2] is var kind && (kind.StartsWith("google_apis", StringComparison.Ordinal) || kind == "default"))
            ?? images.LastOrDefault() ?? throw new InvalidOperationException("No system image.");
        var parts = image.Split('/');
        var (target, imageKind, abi) = (parts[1], parts[2], parts[3]);
        var playStore = imageKind.StartsWith("google_apis_playstore", StringComparison.Ordinal);
        var tag = playStore ? "google_apis_playstore" : imageKind.StartsWith("google_apis", StringComparison.Ordinal) ? "google_apis" : imageKind;
        var display = playStore ? "Google Play" : tag == "google_apis" ? "Google APIs" : tag;

        Directory.CreateDirectory(DevicesFolder);
        var name = "D1V_Phone";
        var number = 1;
        string At(string suffix) => Path.Combine(DevicesFolder, name + suffix);
        while (File.Exists(At(".ini")) || Directory.Exists(At(".avd"))) name = "D1V_Phone_" + ++number;
        var folder = At(".avd");
        Directory.CreateDirectory(folder);
        string[] config =
        [
            "PlayStore.enabled=" + (playStore ? "yes" : "no"), "abi.type=" + abi, "avd.ini.encoding=UTF-8",
            "disk.dataPartition.size=6G", "hw.accelerometer=yes", "hw.cpu.arch=" + abi, "hw.cpu.ncore=4",
            "hw.device.manufacturer=Google", "hw.device.name=pixel_7", "hw.gpu.enabled=yes", "hw.gpu.mode=auto",
            "hw.initialOrientation=portrait", "hw.keyboard=yes", "hw.lcd.density=420", "hw.lcd.height=2400",
            "hw.lcd.width=1080", "hw.mainKeys=no", "hw.ramSize=2048", $"image.sysdir.1={image}/",
            "tag.display=" + display, "tag.id=" + tag, "tag.ids=" + tag, "target=" + target,
        ];
        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(folder, "config.ini"), string.Join('\n', config) + "\n", utf8);
        // The .ini last: a device is listed only once it is whole.
        using var ini = new FileStream(At(".ini"), FileMode.CreateNew);
        ini.Write(utf8.GetBytes($"avd.ini.encoding=UTF-8\npath={folder}\ntarget={target}\n"));
        return name;
    }

    private static IEnumerable<string> Folders(string parent)
    {
        try { return Directory.Exists(parent) ? Directory.GetDirectories(parent).Select(p => Path.GetFileName(p)!).ToArray() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Order with runs of digits compared as numbers, so android-9 comes before android-35.</summary>
    internal static int NaturalCompare(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                var si = i;
                var sj = j;
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                var x = a[si..i].TrimStart('0');
                var y = b[sj..j].TrimStart('0');
                var order = x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);
                if (order != 0) return order;
                continue;
            }
            var next = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
            if (next != 0) return next;
            i++;
            j++;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}
