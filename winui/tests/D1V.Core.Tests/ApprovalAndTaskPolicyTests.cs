using D1V.Core.Demo;
using D1V.Core.Protocol;
using D1V.Core.Store;
using D1V.Core.Workbench;
using Xunit;

namespace D1V.Core.Tests;

public sealed class ApprovalAuthenticationPolicyTests
{
    private const string Home = @"C:\Users\me";

    private static readonly LocalSessionInfo Session = new()
    {
        Id = "ses_1", Title = "Shop", Cwd = @"C:\src\shop", State = LocalSessionState.Waiting, Model = "m",
    };

    private static LocalApproval Shell(string command, bool localOnly = false) =>
        new("a1", "c1", "shell", "Run", command, LocalOnly: localOnly);

    private static bool Dangerous(LocalApproval approval) => ApprovalAuthenticationPolicy.IsDangerous(approval, Session, Home);

    [Theory]
    [InlineData("npm test")]
    [InlineData(@"type C:\SRC\Shop\package.json")]
    [InlineData("cat src/cart.ts > /dev/null 2>/dev/null")]
    [InlineData("cat /c/src/shop/package.json")]
    [InlineData(@"node ..\shop\a.js")]
    [InlineData(@"git -C ""C:\src\shop"" status")]
    public void CommandsInsideTheProjectAreNotDangerous(string command) => Assert.False(Dangerous(Shell(command)));

    [Theory]
    [InlineData(@"type C:\Windows\win.ini")]
    [InlineData(@"type C:\src\shop-secret\a")]
    [InlineData(@"cat ..\other\a")]
    [InlineData(@"cat src/../../other")]
    [InlineData(@"cat ~/.ssh/id_rsa")]
    [InlineData(@"type %USERPROFILE%\.npmrc")]
    [InlineData(@"gc $env:USERPROFILE\.npmrc")]
    [InlineData(@"Get-Content -Path:C:\Windows\win.ini")]
    [InlineData(@"dir \\server\share")]
    [InlineData(@"cat /etc/passwd")]
    [InlineData("rm -rf /c")]
    [InlineData("cat /d/secrets")]
    [InlineData(@"echo x >C:\x.txt")]
    [InlineData(@"tool --out=""D:\My Files\x""")]
    public void PathsOutsideTheProjectAreDangerous(string command) => Assert.True(Dangerous(Shell(command)));

    [Fact]
    public void AFileEditPathKeepsItsSpaces()
    {
        var session = Session with { Cwd = @"C:\My Projects\shop" };
        var edit = new LocalApproval("a1", "c1", "edit", "Edit", "C:\\My Projects\\shop\\a.ts\nC:\\My Projects\\shop\\b.ts");
        Assert.False(ApprovalAuthenticationPolicy.IsDangerous(edit, session, Home));
        Assert.True(ApprovalAuthenticationPolicy.IsDangerous(edit with { Subject = @"C:\My Projects\other\a.ts" }, session, Home));
    }

    [Fact]
    public void AWorktreeAndItsProjectRootBothCountAsInside()
    {
        var session = Session with { Cwd = @"D:\trees\fix", ProjectRoot = @"C:\src\shop" };
        Assert.False(ApprovalAuthenticationPolicy.IsDangerous(Shell(@"type C:\src\shop\a D:\trees\fix\b"), session, Home));
    }

    [Fact]
    public void FlaggedOrUnknownIsDangerous()
    {
        Assert.True(Dangerous(Shell("ls", localOnly: true)));
        Assert.True(ApprovalAuthenticationPolicy.IsDangerous(Shell("ls"), null, Home));
    }

    [Theory]
    [InlineData(false, LocalDecision.AllowAlways, "ls", false)]
    [InlineData(true, LocalDecision.AllowAlways, "ls", true)]
    [InlineData(true, LocalDecision.AllowOnce, "ls", false)]
    [InlineData(true, LocalDecision.AllowOnce, @"type C:\x", true)]
    [InlineData(true, LocalDecision.Reject, @"type C:\x", false)]
    public void WhenVerificationIsDue(bool enabled, LocalDecision decision, string command, bool due) =>
        Assert.Equal(due, ApprovalAuthenticationPolicy.RequiresAuthentication(decision, Shell(command), Session, enabled, Home));

    [Fact]
    public async Task TheGateAsksOnlyWhenDue()
    {
        var asked = 0;
        var gate = new ApprovalVerification(() => true, () => { asked++; return Task.FromResult(false); }, Home);
        Assert.True(await gate.AllowsAsync(Shell("ls"), Session, LocalDecision.AllowOnce));
        Assert.False(await gate.AllowsAsync(Shell("ls"), Session, LocalDecision.AllowAlways));
        Assert.Equal(1, asked);
    }
}

public sealed class TaskNotificationPolicyTests
{
    private static LocalTaskInfo Task(LocalTaskState state, string id = "t1") => new()
    {
        Id = id, Kind = LocalTaskKind.Shell, Title = "dev", Origin = new LocalOrigin { SessionId = "s1" }, State = state,
    };

    [Theory]
    [InlineData(LocalTaskState.Succeeded, false)]
    [InlineData(LocalTaskState.Failed, true)]
    [InlineData(LocalTaskState.Lost, true)]
    public void AnActiveTaskThatEndsIsNews(LocalTaskState state, bool failed)
    {
        var policy = new TaskNotificationPolicy();
        Assert.Empty(policy.Update(true, [Task(LocalTaskState.Running)]));
        Assert.Equal(failed, Assert.Single(policy.Update(true, [Task(state)])).Failed);
        Assert.Empty(policy.Update(true, [Task(state)]));
    }

    [Fact]
    public void StoppedUnseenAndBaselineTasksAreNot()
    {
        var policy = new TaskNotificationPolicy();
        Assert.Empty(policy.Update(true, [Task(LocalTaskState.Failed)]));
        Assert.Empty(policy.Update(true, [Task(LocalTaskState.Failed), Task(LocalTaskState.Failed, "t2")]));
        Assert.Empty(policy.Update(true, [Task(LocalTaskState.Running, "t3")]));
        Assert.Empty(policy.Update(true, [Task(LocalTaskState.Stopped, "t3")]));
        // Disconnected, then the first look after connecting again: both baselines.
        Assert.Empty(policy.Update(true, [Task(LocalTaskState.Running)]));
        Assert.Empty(policy.Update(false, [Task(LocalTaskState.Failed)]));
        Assert.Empty(policy.Update(true, [Task(LocalTaskState.Failed)]));
    }

    [Theory]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, false, true)]
    public void FailuresShowUnlessOnScreenSuccessesOnlyInTheBackground(bool failed, bool active, bool onScreen, bool shown) =>
        Assert.Equal(shown, TaskNotificationPolicy.ShouldNotify(failed, active, onScreen));
}

/// <summary>The store's gate: every answer goes through it.</summary>
public sealed class ApprovalGateTests
{
    [Fact]
    public Task ARefusedVerificationSendsNothing() => StoreTesting.OnUi(async ui =>
    {
        using var daemon = new DemoLocalDaemon(TimeSpan.FromSeconds(0.01));
        var store = LocalAgentStore.Scripted(daemon.Connect, ui);
        store.Connect(launchDaemon: false);
        await StoreTesting.Eventually(() => store.Connection.IsConnected, "not connected");
        var approval = new LocalApproval("a1", "c1", "shell", "Run", "ls");
        int Sent() => daemon.ReceivedParams<LocalApprovalsRespondParams>(LocalMethod.ApprovalsRespond).Count;

        store.ApprovalGate = (_, _, _) => Task.FromResult(false);
        Assert.False(await store.RespondAsync(approval, "ses_checkout", LocalDecision.AllowOnce));
        Assert.False(await store.RespondAsync(approval, "ses_checkout", LocalDecision.AllowAlways));
        store.ApprovalGate = (_, _, _) => throw new InvalidOperationException("no hello");
        Assert.False(await store.RespondAsync(approval, "ses_checkout", LocalDecision.AllowOnce));
        Assert.Equal(0, Sent());

        // A rejection is not an allow: it is never held back.
        await store.RespondAsync(approval, "ses_checkout", LocalDecision.Reject);
        Assert.Equal(1, Sent());
        store.Disconnect();
    });
}
