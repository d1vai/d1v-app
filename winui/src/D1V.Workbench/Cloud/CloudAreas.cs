using D1V.Workbench.Cloud.Areas.Account;
using D1V.Workbench.Cloud.Areas.Chat;
using D1V.Workbench.Cloud.Areas.Community;
using D1V.Workbench.Cloud.Areas.Projects;
using D1V.Workbench.Cloud.Areas.Terminal;
using D1V.Workbench.Onboarding;

namespace D1V.Workbench.Cloud;

/// <summary>Every area, registered once: building one means editing only its folder.</summary>
public static class CloudAreas
{
    private static readonly ICloudArea[] All = [new ProjectsArea(), new ChatArea(), new TerminalArea(), new CommunityArea(), new AccountArea()];

    public static ICloudArea? Find(CloudRoute route) => All.FirstOrDefault(a => a.Handles(route));

    /// <summary>The route of a sidebar page, when the app shows it itself (else the web does).</summary>
    public static CloudRoute? NativeRoute(CloudPage page)
    {
        CloudRoute? route = page switch
        {
            CloudPage.Projects => new ProjectsRoute(),
            CloudPage.Community => new CommunityRoute(),
            _ => null,
        };
        return route is not null && Find(route) is not null ? route : null;
    }
}
