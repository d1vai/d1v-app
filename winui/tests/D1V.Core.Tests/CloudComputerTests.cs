using D1V.Core.Demo;
using D1V.Core.Json;
using D1V.Core.Protocol;
using D1V.Core.Store;

namespace D1V.Core.Tests;

public sealed class CloudComputerTests
{
    [Fact]
    public void StatusReadsTheContractAndToleratesAnOlderDaemon()
    {
        var status = Wire.Decode<LocalRemoteStatus>("""
            {"enabled":true,"connection":"online","problem":null,"name":"PC","paused":true,"plan":"free","max_computers":1,
             "host_id":"h","account_id":"42","account_label":"me@example.com","keep_awake":false,
             "devices":[{"device_id":"d","name":"iPhone","platform":"ios","model":"iPhone 17","access":"control","online":true,"added_at":1,"last_seen_at":2}],
             "requests":[{"request_id":"r","device_id":"e","name":"iPad","platform":"ipados","model":"","code":"123456","expires_at":0}],
             "signed_in":[{"device_id":"s","name":"Phone","platform":"android","model":"","last_seen_at":0}]}
            """);
        Assert.Equal(LocalRemoteConnection.Online, status.Connection);
        Assert.Equal(LocalRemoteAccess.Control, status.Devices[0].Access);
        Assert.Equal(1, status.MaxComputers);
        Assert.True(status.Paused);
        Assert.False(status.KeepAwake);
        var old = Wire.Decode<LocalRemoteStatus>("""{"enabled":false,"connection":"later"}""");
        Assert.Equal(LocalRemoteConnection.Unknown, old.Connection);
        Assert.True(old.KeepAwake);
        Assert.Empty(old.Devices);
    }

    [Fact]
    public void TheTokenIsNeverPrinted() =>
        Assert.DoesNotContain("s3cret", new LocalRemoteEnableParams("s3cret", "42", "me", "PC").ToString());

    [Fact]
    public Task TurningItOnLettingADeviceInAndSigningOut() => StoreTesting.OnUi(async ui =>
    {
        var daemon = new DemoLocalDaemon(stepDelay: TimeSpan.Zero, tickInterval: null);
        var store = LocalAgentStore.Scripted(daemon.Connect, ui);
        var remote = store.Remote;
        LocalRemoteAccount? account = null;
        remote.Account = () => account;
        remote.UserToken = () => "token";
        remote.DeviceName = () => "Test PC";
        store.Connect(launchDaemon: false);
        await StoreTesting.Eventually(() => remote.Status is not null);

        Assert.Equal(CloudComputerState.SignedOut, remote.State);
        Assert.False(remote.CanSwitch);
        await remote.SetEnabledAsync(true);
        Assert.Empty(daemon.ReceivedParams<LocalRemoteEnableParams>(LocalMethod.RemoteEnable));

        account = new("42", "me@example.com");
        Assert.Equal(CloudComputerState.Off, remote.State);
        await remote.SetEnabledAsync(true);
        Assert.Equal("Test PC", daemon.ReceivedParams<LocalRemoteEnableParams>(LocalMethod.RemoteEnable).Single().Name);
        Assert.Equal(CloudComputerState.Asking, remote.State);
        var request = remote.PresentedRequest!;

        remote.Dismiss(request.RequestId);
        Assert.Null(remote.PresentedRequest);
        Assert.Single(remote.Requests);
        remote.Show(request.RequestId);
        await remote.RespondAsync(request.RequestId, allow: true, LocalRemoteAccess.View);
        Assert.Empty(remote.Requests);
        Assert.Equal(CloudComputerState.Connected, remote.State);
        Assert.Equal(1, remote.ConnectedCount);

        await remote.SetAccessAsync(request.DeviceId, LocalRemoteAccess.Full);
        Assert.Equal(LocalRemoteAccess.Full, remote.Status!.Devices.Single(d => d.DeviceId == request.DeviceId).Access);
        await remote.RemoveAsync(request.DeviceId);
        Assert.DoesNotContain(remote.Status!.Devices, d => d.DeviceId == request.DeviceId);
        await remote.SetKeepAwakeAsync(false);
        Assert.False(remote.Status!.KeepAwake);

        await remote.SignOutAsync();
        await remote.RefreshAsync();
        Assert.False(remote.IsOn);
        Assert.Null(remote.Status!.AccountId);
    });

    [Fact]
    public Task AnotherAccountsComputerIsForgotten() => StoreTesting.OnUi(async ui =>
    {
        var daemon = new DemoLocalDaemon(stepDelay: TimeSpan.Zero, tickInterval: null);
        var store = LocalAgentStore.Scripted(daemon.Connect, ui);
        var remote = store.Remote;
        var account = new LocalRemoteAccount("42", "me");
        remote.Account = () => account;
        remote.UserToken = () => "token";
        store.Connect(launchDaemon: false);
        await StoreTesting.Eventually(() => remote.Status is not null);
        await remote.SetEnabledAsync(true);

        account = new("7", "other");
        await remote.RefreshAsync();
        await StoreTesting.Eventually(() => remote.Status is { Enabled: false, AccountId: null });
    });

    [Fact]
    public Task AnOlderDaemonHidesIt() => StoreTesting.OnUi(async ui =>
    {
        var daemon = new DemoLocalDaemon(tickInterval: null, withoutMethods: [LocalMethod.RemoteStatus]);
        var store = LocalAgentStore.Scripted(daemon.Connect, ui);
        store.Connect(launchDaemon: false);
        await StoreTesting.Eventually(() => !store.Remote.IsSupported);
    });
}
