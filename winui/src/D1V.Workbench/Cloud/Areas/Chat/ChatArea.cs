using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Chat;

/// <summary>A project's chat (<c>ProjectRoute</c> with the Chat tab). Not built yet: the frame offers it on d1v.ai (winui/docs/CLOUD-PAGES.md).</summary>
public sealed class ChatArea : ICloudArea
{
    public bool Handles(CloudRoute route) => false;

    public UIElement Create(CloudRoute route, CloudContext context) => throw new InvalidOperationException($"{route} is not built");
}
