using D1V.Core.Account;
using D1V.Core.Client;
using D1V.Core.Demo;
using D1V.Core.Protocol;
using D1V.Core.Store;
using D1V.Core.Transport;

namespace D1V.Core.Tests;

/// <summary>
/// Several D1V accounts on one PC (AccountSwitchTests.swift): saved accounts, switching, signing
/// out of one, what a switch clears, and the Stop button's "stopping" state.
/// </summary>
public sealed class AccountSwitchTests
{
    private const string Second = "blair@example.com";
    private const string Password = "second-password-not-real";

    private static DemoAccountBackend TwoAccounts()
    {
        var backend = new DemoAccountBackend();
        backend.AddAccount(Second, Password, nickname: "Blair", referral: "D1VLAB");
        return backend;
    }

    /// <summary>Signed in as the second account, with the demo account saved.</summary>
    private static async Task<(AccountFixture Fixture, long First, long Other)> SignedInTwice(IUiDispatcher ui)
    {
        var f = new AccountFixture(ui, backend: TwoAccounts());
        await f.SignInAsync();
        var first = f.Account.User!.Id;
        f.Account.BeginAddingAccount();
        await f.Account.SignInWithPasswordAsync(Second, Password);
        return (f, first, f.Account.User!.Id);
    }

    [Fact]
    public Task AnInstallWithOneStoredTokenListsItsAccountAfterUpgrade() => StoreTesting.OnUi(async ui =>
    {
        var backend = new DemoAccountBackend();
        var token = backend.MintToken();
        var f = new AccountFixture(ui, token, backend);
        f.Cache.Set(AccountStore.UserCacheKey, new AccountUser(41, Email: DemoAccountBackend.DemoEmail).ToCacheJson());
        backend.Offline = true;
        await f.Account.RestoreAsync();

        Assert.True(f.Account.IsSignedIn);
        Assert.Equal([41L], f.Account.Accounts.Select(a => a.Id));
        Assert.Equal(token, f.Tokens.Read(41));
        Assert.Equal(token, f.Tokens.Read());
        Assert.DoesNotContain(token, f.Cache.Get(AccountStore.SavedAccountsKey)!);
    });

    [Fact]
    public Task AddingKeepsTheCurrentAccountAndSavesNoTokenInSettings() => StoreTesting.OnUi(async ui =>
    {
        var f = new AccountFixture(ui, backend: TwoAccounts());
        await f.SignInAsync();
        var token = f.Api.Token;

        f.Account.BeginAddingAccount();
        Assert.True(f.Account.IsAddingAccount);
        await Assert.ThrowsAsync<AccountApiException>(() => f.Account.SignInWithPasswordAsync(Second, "wrong-password"));
        Assert.True(f.Account.IsSignedIn);
        Assert.Equal(token, f.Api.Token);
        f.Account.CancelAddingAccount();
        Assert.False(f.Account.IsAddingAccount);

        f.Account.BeginAddingAccount();
        await f.Account.SignInWithPasswordAsync(Second, Password);
        Assert.False(f.Account.IsAddingAccount);
        Assert.Equal(Second, f.Account.User?.Email);
        Assert.Equal(["Avery", "Blair"], f.Account.Accounts.Select(a => a.Name));
        Assert.Equal(["Avery"], f.Account.OtherAccounts.Select(a => a.Name));
        var saved = f.Cache.Get(AccountStore.SavedAccountsKey)!;
        foreach (var account in f.Account.Accounts) Assert.DoesNotContain(f.Tokens.Read(account.Id)!, saved);
        // Another launch finds both.
        var again = new AccountStore(f.Api, f.Tokens, f.Cache, ui);
        Assert.Equal(f.Account.Accounts, again.Accounts);
        f.Log.AssertClean(token, f.Api.Token, Password);
    });

    [Fact]
    public Task TheNextAccountStartsOnlyAfterTheOldOneIsCleared() => StoreTesting.OnUi(async ui =>
    {
        var (f, first, other) = await SignedInTwice(ui);
        var cleanup = new TaskCompletionSource();
        var ended = new List<AccountSessionEnd>();
        f.Account.SessionEnded += end =>
        {
            ended.Add(end);
            f.Account.DelayNextSession(cleanup.Task);
        };
        var signedIn = 0;
        f.Account.SignedInEvent += () => signedIn++;
        var session = f.Account.SessionNumber;

        var switching = f.Account.SwitchAccountAsync(first);
        await StoreTesting.Eventually(() => f.Account.Phase == AccountPhase.Switching, "not switching");
        Assert.True(f.Account.IsSwitching);
        Assert.False(f.Account.IsSignedIn);
        Assert.Null(f.Account.User);
        Assert.Null(f.Account.Membership);
        Assert.Null(f.Cache.Get(AccountStore.MembershipCacheKey));
        Assert.Null(f.Api.Token);
        Assert.Equal(0, signedIn);

        cleanup.SetResult();
        await switching;
        Assert.Equal([AccountSessionEnd.Switched], ended);
        Assert.Equal(1, signedIn);
        Assert.Equal(first, f.Account.User?.Id);
        Assert.Equal(f.Tokens.Read(first), f.Api.Token);
        Assert.Equal(f.Api.Token, f.Tokens.Read());
        Assert.True(f.Account.SessionNumber > session);
        Assert.Equal([other], f.Account.OtherAccounts.Select(a => a.Id));
    });

    [Fact]
    public Task ANetworkFailureOrAnInconclusive401ChangesNothing() => StoreTesting.OnUi(async ui =>
    {
        var (f, first, other) = await SignedInTwice(ui);
        var token = f.Api.Token;

        f.Backend.Offline = true;
        await f.Account.SwitchAccountAsync(first);
        Assert.NotNull(f.Account.SwitchError);
        AssertUnchanged();

        f.Backend.Offline = false;
        f.Backend.Failures["/api/user/info"] = new Queue<int>([401]);
        f.Backend.Failures["/api/user/token/refresh"] = new Queue<int>([503]);
        await f.Account.SwitchAccountAsync(first);
        AssertUnchanged();

        void AssertUnchanged()
        {
            Assert.Equal(other, f.Account.User?.Id);
            Assert.Equal(token, f.Api.Token);
            Assert.False(f.Account.SessionExpired);
            Assert.Equal(2, f.Account.Accounts.Count);
            Assert.NotNull(f.Tokens.Read(first));
        }
    });

    [Fact]
    public Task ARejectedSavedTokenRemovesThatAccountOnly() => StoreTesting.OnUi(async ui =>
    {
        var (f, first, other) = await SignedInTwice(ui);
        var token = f.Api.Token;
        f.Backend.RevokeSessions(DemoAccountBackend.DemoEmail);

        await f.Account.SwitchAccountAsync(first);

        Assert.True(f.Account.SessionExpired);
        Assert.True(f.Account.IsSignedIn);
        Assert.Equal(other, f.Account.User?.Id);
        Assert.Equal(token, f.Api.Token);
        Assert.Null(f.Tokens.Read(first));
        Assert.Equal([other], f.Account.Accounts.Select(a => a.Id));
    });

    [Fact]
    public Task SigningOutGoesOnWithTheNextAccountAndRemovingAnotherRemovesOnlyIt() => StoreTesting.OnUi(async ui =>
    {
        var (f, first, other) = await SignedInTwice(ui);
        await f.Account.SignOutCurrentAsync();
        Assert.Equal(first, f.Account.User?.Id);
        Assert.Null(f.Tokens.Read(other));
        Assert.Equal([first], f.Account.Accounts.Select(a => a.Id));

        f.Account.BeginAddingAccount();
        await f.Account.SignInWithPasswordAsync(Second, Password);
        var token = f.Api.Token;
        await f.Account.RemoveAccountAsync(first);
        Assert.Equal(token, f.Api.Token);
        Assert.Null(f.Tokens.Read(first));
        Assert.Single(f.Account.Accounts);

        await f.Account.SignOutCurrentAsync();
        Assert.Equal(AccountPhase.SignedOut, f.Account.Phase);
        Assert.Empty(f.Account.Accounts);
        Assert.Null(f.Tokens.Read());
    });

    [Fact]
    public Task AnExpiredSessionLeavesTheOtherAccountsSaved() => StoreTesting.OnUi(async ui =>
    {
        var (f, first, _) = await SignedInTwice(ui);
        f.Backend.RevokeSessions(Second);
        await Assert.ThrowsAsync<AccountApiException>(() => f.Account.RefreshUserAsync());
        await StoreTesting.Eventually(() => !f.Account.IsSignedIn, "not expired");
        Assert.True(f.Account.SessionExpired);
        Assert.Equal([first], f.Account.Accounts.Select(a => a.Id));
        await f.Account.SwitchAccountAsync(first);
        Assert.Equal(first, f.Account.User?.Id);
        Assert.False(f.Account.SessionExpired);
    });

    /// <summary>Holds one request until the test lets it go.</summary>
    private sealed class HoldingHttp(DemoAccountBackend backend) : IAccountHttp
    {
        public string? HoldPath;
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Held;

        public async Task<AccountHttpResponse> SendAsync(AccountHttpRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Url.AbsolutePath == HoldPath)
            {
                HoldPath = null;
                Held++;
                await Release.Task;
            }
            return await backend.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public Task ALate401ForTheOldTokenNeitherSignsOutNorRepeatsUnderTheNewOne() => StoreTesting.OnUi(async ui =>
    {
        var backend = TwoAccounts();
        var http = new HoldingHttp(backend);
        var api = new AccountApiClient(http, new Uri("http://127.0.0.1:9/"));
        var account = new AccountStore(api, new MemoryAccountTokenStore(), new Core.Workbench.InMemorySettingsStore(), ui);
        await account.RestoreAsync();
        await account.SignInWithPasswordAsync(DemoAccountBackend.DemoEmail, DemoAccountBackend.DemoPassword);
        account.BeginAddingAccount();
        await account.SignInWithPasswordAsync(Second, Password);
        var old = account.User!.Id;
        await StoreTesting.Eventually(() => account.Membership is not null);

        http.HoldPath = "/api/projects";
        var late = api.ProjectsAsync();
        await StoreTesting.Eventually(() => http.Held == 1);
        backend.RevokeSessions(Second);
        await account.SwitchAccountAsync(account.OtherAccounts[0].Id);
        var calls = backend.CallCount("GET /api/projects");
        http.Release.SetResult();
        await Assert.ThrowsAsync<AccountApiException>(() => late);
        await Task.Delay(50);

        Assert.True(account.IsSignedIn);
        Assert.NotEqual(old, account.User?.Id);
        Assert.False(account.SessionExpired);
        Assert.Equal(calls + 1, backend.CallCount("GET /api/projects"));
    });

    [Fact]
    public Task AWebSignInIsAcceptedWhileAddingAnAccount() => StoreTesting.OnUi(async ui =>
    {
        var f = new AccountFixture(ui);
        await f.SignInAsync();
        var callback = new Uri("d1vai://login?app_state=nobody-asked&code=x");
        Assert.False(await f.Account.HandleCallbackAsync(callback));

        f.Account.BeginAddingAccount();
        var start = f.Account.BeginOAuth(OAuthProvider.GitHub);
        var response = await f.Backend.SendAsync(new AccountHttpRequest(AccountHttpMethod.Get, start, new Dictionary<string, string>(), null, TimeSpan.FromSeconds(5)));
        var answer = new Uri(System.Text.Json.JsonDocument.Parse(response.Body).RootElement.GetString()!);
        Assert.True(await f.Account.HandleCallbackAsync(answer));
        Assert.False(f.Account.IsAddingAccount);
    });

    // MARK: The local daemon

    [Fact]
    public Task ASwitchClearsTheDaemonBeforeTheNewAccountIsSetUp() => StoreTesting.OnUi(async ui =>
    {
        using var daemon = new DemoLocalDaemon(TimeSpan.FromSeconds(0.01));
        var transports = new List<ScriptedLocalTransport>();
        var store = LocalAgentStore.Scripted(() =>
        {
            var t = daemon.Connect();
            transports.Add(t);
            return t;
        }, ui);
        var f = new AccountFixture(ui, backend: TwoAccounts());
        using var link = new AccountWorkbenchLink(f.Account, store, new FixedDeviceIdentity("a1b2c3d4", "Test PC"), f.Cache, () => true, log: f.Log);
        store.Connect(launchDaemon: false);
        await StoreTesting.Eventually(() => store.Connection.IsConnected);
        await f.SignInAsync();
        await StoreTesting.Eventually(() => link.Bootstrap.LastOutcome == DefaultEnvironmentBootstrap.Outcome.Applied);
        var first = (await store.Client.AccountStatusAsync()).DefaultEnv!.ProjectId;

        f.Account.BeginAddingAccount();
        await f.Account.SignInWithPasswordAsync(Second, Password);
        var sent = () => transports.SelectMany(t => t.SentLines).ToList();
        await StoreTesting.Eventually(() => sent().Count(l => l.Contains("account.set_default_env")) == 2, "second account not set up");
        var lines = sent();
        var cleared = lines.FindIndex(l => l.Contains("account.clear_default_env"));
        var set = lines.FindLastIndex(l => l.Contains("account.set_default_env"));
        Assert.InRange(cleared, 0, set - 1);
        Assert.NotEqual(first, (await store.Client.AccountStatusAsync()).DefaultEnv!.ProjectId);
        Assert.Null(f.Cache.Get(DefaultEnvironmentBootstrap.ClearPendingKey));
    });

    [Fact]
    public Task ASignOutWhileTheDaemonIsAwayClearsItOnTheNextConnection() => StoreTesting.OnUi(async ui =>
    {
        using var daemon = new DemoLocalDaemon(TimeSpan.FromSeconds(0.01));
        var store = LocalAgentStore.Scripted(daemon.Connect, ui);
        var f = new AccountFixture(ui);
        using var link = new AccountWorkbenchLink(f.Account, store, new FixedDeviceIdentity("a1b2c3d4", "Test PC"), f.Cache, () => true, log: f.Log);
        await f.SignInAsync();
        f.Account.SignOut();
        Assert.Equal("true", f.Cache.Get(DefaultEnvironmentBootstrap.ClearPendingKey));

        store.Connect(launchDaemon: false);
        await StoreTesting.Eventually(() => f.Cache.Get(DefaultEnvironmentBootstrap.ClearPendingKey) is null, "not cleared on connect");
    });

    // MARK: Stopping

    private static LocalNotification Changed(LocalSessionState state) => new LocalNotification.SessionChanged(
        new LocalSessionInfo { Id = "stop-test", Title = "t", Cwd = "/tmp", Model = "m", State = state });

    [Fact]
    public Task AStopShowsUntilTheTurnEndsOrTheTimeRunsOut() => StoreTesting.OnUi(async ui =>
    {
        using var daemon = new DemoLocalDaemon(TimeSpan.FromSeconds(0.01));
        var store = LocalAgentStore.Scripted(daemon.Connect, ui, new LocalAgentStoreTiming { StopTimeout = TimeSpan.FromMilliseconds(300) });
        store.Connect(launchDaemon: false);
        await StoreTesting.Eventually(() => store.Connection.IsConnected);
        var changes = 0;
        store.PropertyChanged += (_, e) => { if (e.PropertyName == "StoppingSessions") changes++; };

        // The demo daemon knows no such session, so the turn does not end by itself.
        store.Apply(Changed(LocalSessionState.Running));
        store.Interrupt("stop-test");
        Assert.True(store.IsStopping("stop-test"));
        store.Apply(Changed(LocalSessionState.Idle));
        Assert.False(store.IsStopping("stop-test"));

        store.Apply(Changed(LocalSessionState.Running));
        store.Interrupt("stop-test");
        await StoreTesting.Eventually(() => !store.IsStopping("stop-test"), "never reset");
        Assert.True(changes >= 4);
    });

    [Fact]
    public Task AFailedStopLeavesTheButtonUsable() => StoreTesting.OnUi(async ui =>
    {
        using var daemon = new DemoLocalDaemon(TimeSpan.FromSeconds(0.01));
        var store = LocalAgentStore.Scripted(daemon.Connect, ui);
        store.Apply(Changed(LocalSessionState.Running));
        // Not connected: the request fails.
        store.Interrupt("stop-test");
        await StoreTesting.Eventually(() => !store.IsStopping("stop-test"), "still stopping");
    });
}
