using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Terminal;

/// <summary>Cloud shells (<c>TerminalRoute</c>, and <c>ProjectRoute</c> with the Terminal tab). Not built yet: the frame offers it on d1v.ai (winui/docs/CLOUD-PAGES.md).</summary>
public sealed class TerminalArea : ICloudArea
{
    public bool Handles(CloudRoute route) => false;

    public UIElement Create(CloudRoute route, CloudContext context) => throw new InvalidOperationException($"{route} is not built");
}
