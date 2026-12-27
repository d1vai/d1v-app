using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>The project list and a project's Overview tab.</summary>
public sealed class ProjectsArea : ICloudArea
{
    public bool Handles(CloudRoute route) => route is ProjectsRoute or ProjectRoute { Tab: ProjectTab.Overview };

    public UIElement Create(CloudRoute route, CloudContext context) => route is ProjectsRoute
        ? new ProjectsPage(context)
        : new ProjectOverviewPage(context);
}
