using D1V.Platform.Activation;
using D1V.Platform.SystemServices;

namespace D1V.Platform.Tests;

public sealed class TestSeamTests
{
    [Theory]
    [InlineData(true, true, false, @"C:\t\offline", true)]
    [InlineData(false, true, false, @"C:\t\offline", false)]
    [InlineData(true, false, false, @"C:\t\offline", false)]
    [InlineData(true, true, true, @"C:\t\offline", false)]
    [InlineData(true, true, false, @"\\server\share\offline", false)]
    [InlineData(true, true, false, "", false)]
    public void ASeamNeedsAnIsolatedTestInstanceAndALocalPath(bool testMode, bool isolated, bool fromLink, string value, bool honoured)
    {
        var options = new LaunchOptions { TestMode = testMode, Isolated = isolated, FromLink = fromLink };
        Assert.Equal(honoured ? value : null, options.TestPath("D1V_TEST_OFFLINE_FILE", _ => value));
    }

    [Fact]
    public async Task TheOfflineFileTakesThePathAwayAndGivesItBack()
    {
        var file = Path.Combine(Path.GetTempPath(), "d1v-offline-" + Guid.NewGuid().ToString("N"));
        using var monitor = new ConnectivityMonitor(new OfflineFileNetworkPath(new FixedNetworkPath(true), file, TimeSpan.FromMilliseconds(20)));
        monitor.Start();
        Assert.True(monitor.IsOnline);
        try
        {
            File.WriteAllText(file, "");
            await Until(() => !monitor.IsOnline);
        }
        finally { File.Delete(file); }
        await Until(() => monitor.IsOnline);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }
}
