using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using D1V.Core.Android;

namespace D1V.Platform.Android;

/// <summary>The Android SDK, emulators and tools of this PC.</summary>
public sealed class WindowsAndroidHost : IAndroidHost
{
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string DevicesFolder => AndroidSdk.DefaultDevicesFolder(
        Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public bool Supported => RuntimeInformation.OSArchitecture == Architecture.X64;

    public AndroidSdk? Locate(string? chosenFolder) => AndroidSdk.Locate(
        AndroidSdk.Candidates(chosenFolder, Environment.GetEnvironmentVariable, LocalAppData), DevicesFolder);

    public AndroidSdk InstallTarget(string? chosenFolder) =>
        Locate(chosenFolder) ?? new AndroidSdk(AndroidSdk.DefaultRoot(LocalAppData), DevicesFolder);

    public IReadOnlyList<AndroidEmulator> Running() => AndroidEmulator.Running(AndroidEmulator.RunningFolder(LocalAppData), IsEmulator);

    /// <summary>A crashed emulator's process id may belong to something else by now.</summary>
    private static bool IsEmulator(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            return name.StartsWith("emulator", StringComparison.OrdinalIgnoreCase) || name.StartsWith("qemu", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }

    public async Task<bool> AcceleratedAsync(AndroidSdk sdk)
    {
        // A check that cannot be run does not stand in the way; starting will tell.
        return await RunAsync(sdk, sdk.Emulator, TimeSpan.FromSeconds(20), "-accel-check") is not > 0;
    }

    public Func<bool> Start(string name, AndroidSdk sdk, bool softwareGraphics)
    {
        var start = Tool(sdk, sdk.Emulator, "-avd", name, "-no-window", "-no-boot-anim", "-grpc-use-token",
            "-gpu", softwareGraphics ? "swiftshader_indirect" : "host");
        var process = Process.Start(start) ?? throw new InvalidOperationException("The emulator did not start.");
        return () => process.HasExited;
    }

    public async Task StopAsync(AndroidSdk sdk, AndroidEmulator device) =>
        await RunAsync(sdk, sdk.Adb, TimeSpan.FromSeconds(15), "-s", device.Serial, "emu", "kill");

    public IAndroidConnection Connect(AndroidEmulator device) => new EmulatorClient(device);

    private static ProcessStartInfo Tool(AndroidSdk sdk, string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = sdk.Root,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["ANDROID_HOME"] = sdk.Root;
        start.Environment.Remove("ANDROID_SDK_ROOT");
        start.Environment["ANDROID_AVD_HOME"] = sdk.DevicesFolder;
        return start;
    }

    /// <summary>The exit code, or null when the tool could not be run or did not finish.</summary>
    private static async Task<int?> RunAsync(AndroidSdk sdk, string executable, TimeSpan limit, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(Tool(sdk, executable, arguments));
            if (process is null) return null;
            using var timeout = new CancellationTokenSource(limit);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                process.Kill();
                return null;
            }
            return process.ExitCode;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException) { return null; }
    }
}
