using D1V.Core.Android;
using D1V.Workbench.Common;

namespace D1V.Workbench.Tests;

/// <summary>The Android pane's keys that are put together at run time.</summary>
public sealed class AndroidStringsTests
{
    [Fact]
    public void EveryComponentAndErrorHasBothLanguages()
    {
        var keys = Enum.GetNames<AndroidComponent>().SelectMany(c => new[] { "Android_" + c, $"Android_{c}Detail" })
            .Concat(Enum.GetValues<AndroidInstallError>().Select(e => $"Android_Error{e}"));
        foreach (var key in keys)
        {
            Assert.True(ViewStrings.Table("en-US").ContainsKey(key), key);
            Assert.True(ViewStrings.Table("zh-Hans").ContainsKey(key), key);
        }
    }
}
