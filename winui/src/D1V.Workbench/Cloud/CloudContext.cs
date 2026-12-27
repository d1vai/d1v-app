using System.Runtime.CompilerServices;
using D1V.Core.Account;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud;

// The contract between the cloud pages' frame (CloudHostView) and the areas that fill it. See
// winui/docs/CLOUD-PAGES.md.

/// <summary>The cloud models shared by every window, one per <see cref="WorkbenchServices"/>.</summary>
public sealed class CloudServices
{
    private static readonly ConditionalWeakTable<WorkbenchServices, CloudServices> Instances = [];

    private CloudServices(AccountStore account) => Projects = new ProjectsModel(new ProjectsApi(account.Api), account);

    public ProjectsModel Projects { get; }

    /// <summary>Null in a build without an account.</summary>
    public static CloudServices? For(WorkbenchServices services) =>
        services.Account is { } account ? Instances.GetValue(services, _ => new CloudServices(account)) : null;
}

/// <summary>What the shell does for the cloud pages.</summary>
public sealed record CloudShell(Action<Uri> OpenWeb, Action ShowSignIn, Action<string> ShowSettings)
{
    /// <summary>The app's terminal control attached to a screen; disposable. Null where there is none.</summary>
    public Func<D1V.Platform.Terminal.TerminalSession, UIElement>? CreateTerminal { get; init; }
}

/// <summary>What an area gets to build a page. Views are only built while signed in.</summary>
public sealed record CloudContext(WorkbenchServices Services, CloudServices Cloud, CloudNavigator Navigator, CloudShell Shell)
{
    public AccountStore Account => Services.Account!;
    /// <summary>The d1v.ai client, with the session's token. Build area APIs on top of it.</summary>
    public AccountApiClient Api => Account.Api;
    /// <summary>On a project's tab: the project's model, shared by its tabs. Else null.</summary>
    public ProjectDetailModel? Project { get; init; }
}

/// <summary>A page that can reload what it shows (the connection came back).</summary>
public interface ICloudPage
{
    void Refresh();
}

/// <summary>A group of cloud pages. Each area lives in its own folder under <c>Cloud/Areas</c>.</summary>
public interface ICloudArea
{
    /// <summary>True when the app shows this route itself; otherwise the frame offers it on d1v.ai.</summary>
    bool Handles(CloudRoute route);

    /// <summary>
    /// A new view of a handled route. The frame keeps it while the route's entry is on the stack; it
    /// may be unloaded and loaded again, so subscribe on Loaded and let go on Unloaded.
    /// </summary>
    UIElement Create(CloudRoute route, CloudContext context);
}
