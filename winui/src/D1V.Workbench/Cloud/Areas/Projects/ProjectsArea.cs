using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>The project list and a project's tabs, except Chat and Terminal (their own areas).</summary>
public sealed class ProjectsArea : ICloudArea
{
    public bool Handles(CloudRoute route) => route is ProjectsRoute
        or ProjectRoute { Tab: not (ProjectTab.Chat or ProjectTab.Terminal) };

    public UIElement Create(CloudRoute route, CloudContext context) => route is ProjectRoute project
        ? project.Tab switch
        {
            ProjectTab.Deployments => new DeploymentsPage(context),
            ProjectTab.Environment => new EnvVarsPage(context),
            ProjectTab.Domains => new DomainsPage(context),
            ProjectTab.Database => new DatabasePage(context),
            ProjectTab.Analytics => new AnalyticsPage(context),
            ProjectTab.Storage => new StoragePage(context),
            ProjectTab.Payments => new PaymentsPage(context),
            ProjectTab.Repository => new RepositoryPage(context),
            _ => new ProjectOverviewPage(context),
        }
        : new ProjectsPage(context);
}
