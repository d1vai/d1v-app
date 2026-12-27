using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Terminal;

/// <summary>Cloud shells (<c>TerminalRoute</c>, and <c>ProjectRoute</c> with the Terminal tab).</summary>
public sealed class TerminalArea : ICloudArea
{
    public bool Handles(CloudRoute route) => route is TerminalRoute or ProjectRoute { Tab: ProjectTab.Terminal };

    public UIElement Create(CloudRoute route, CloudContext context) =>
        new TerminalPanel(context, route is ProjectRoute project ? project.ProjectId : (route as TerminalRoute)?.ProjectId);
}
