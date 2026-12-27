using D1V.Core.Android;

namespace D1V.Core.Tests;

public sealed class AndroidSdkTests
{
    [Fact]
    public void CandidatesPreferTheChosenFolderAndDropDuplicates()
    {
        var local = Path.Combine(Path.GetTempPath(), "local");
        var chosen = Path.Combine(Path.GetTempPath(), "chosen");
        var environment = new Dictionary<string, string?> { ["ANDROID_HOME"] = chosen, ["ANDROID_SDK_ROOT"] = "relative/sdk" };
        var found = AndroidSdk.Candidates(chosen, environment.GetValueOrDefault, local);
        Assert.Equal([chosen, Path.Combine(local, "Android", "Sdk")], found);
    }

    [Fact]
    public void DevicesFolderFollowsTheEnvironment()
    {
        Assert.Equal("a", AndroidSdk.DefaultDevicesFolder(n => n == "ANDROID_AVD_HOME" ? "a" : null, "p"));
        Assert.Equal(Path.Combine("u", "avd"), AndroidSdk.DefaultDevicesFolder(n => n == "ANDROID_USER_HOME" ? "u" : null, "p"));
        Assert.Equal(Path.Combine("p", ".android", "avd"), AndroidSdk.DefaultDevicesFolder(_ => null, "p"));
    }

    [Fact]
    public void LocatePicksTheMostCompleteSdkAndNothingForEmptyFolders()
    {
        using var partial = new FakeSdk();
        partial.Write("sdk/platform-tools/adb.exe");
        using var full = new FakeSdk();
        full.Tools();
        full.Image();
        Assert.Equal(full.Root, AndroidSdk.Locate([partial.Root, full.Root], full.Devices)!.Root);
        Assert.Null(AndroidSdk.Locate([Path.Combine(full.Folder, "none")], full.Devices));
        Assert.Equal([AndroidComponent.Device], full.Sdk.Missing());
    }

    [Fact]
    public void ImagesAreInNaturalOrder()
    {
        using var sdk = new FakeSdk();
        sdk.Image("android-9");
        sdk.Image("android-35");
        sdk.Write("sdk/system-images/android-36/google_apis/arm64-v8a/system.img");
        Assert.Equal(["system-images/android-9/google_apis/x86_64", "system-images/android-35/google_apis/x86_64"], sdk.Sdk.Images());
    }

    [Fact]
    public void CreatedDevicesAreListedWhileTheirImageIsThere()
    {
        using var sdk = new FakeSdk();
        sdk.Tools();
        sdk.Image("android-34", "android-wear");
        sdk.Image("android-33");
        Assert.Equal("D1V_Phone", sdk.Sdk.CreateDevice());
        Assert.Equal("D1V_Phone_2", sdk.Sdk.CreateDevice());
        Assert.Equal(["D1V_Phone", "D1V_Phone_2"], sdk.Sdk.Devices());
        var config = AndroidSdk.Settings(Path.Combine(sdk.Devices, "D1V_Phone.avd", "config.ini"))!;
        Assert.Equal("system-images/android-33/google_apis/x86_64/", config["image.sysdir.1"]);
        Assert.Equal("x86_64", config["hw.cpu.arch"]);
        Assert.Empty(sdk.Sdk.Missing());
        Directory.Delete(Path.Combine(sdk.Root, "system-images"), recursive: true);
        Assert.Empty(sdk.Sdk.Devices());
    }

    [Fact]
    public void RunningEmulatorsComeFromLiveDiscoveryFiles()
    {
        using var folder = new FakeSdk();
        folder.Write("avd/Phone.avd/config.ini", "hw.lcd.width=1440\nhw.lcd.height=3120\n");
        var live = $"grpc.port=8554\ngrpc.token=secret\nport.serial=5554\navd.id=Phone\navd.name=Pretty\navd.dir={Path.Combine(folder.Devices, "Phone.avd")}\n";
        folder.Write("running/pid_10.ini", live);
        folder.Write("running/pid_11.ini", live);
        folder.Write("running/pid_x.ini", live);
        folder.Write("running/pid_12.ini", "port.serial=5556\navd.name=NoGrpc\n");
        var found = Assert.Single(AndroidEmulator.Running(Path.Combine(folder.Folder, "running"), pid => pid != 11));
        Assert.Equal(("Phone", "emulator-5554", 8554, "secret", 1440, 3120), (found.Name, found.Serial, found.Port, found.Token, found.Width, found.Height));
        Assert.DoesNotContain("secret", found.ToString());
    }
}
