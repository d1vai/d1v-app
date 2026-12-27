using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Community;

/// <summary>Community (<c>CommunityRoute</c>, <c>CommunityPostRoute</c>, <c>PublicUserRoute</c>). Not built yet: the frame offers it on d1v.ai (winui/docs/CLOUD-PAGES.md).</summary>
public sealed class CommunityArea : ICloudArea
{
    public bool Handles(CloudRoute route) => false;

    public UIElement Create(CloudRoute route, CloudContext context) => throw new InvalidOperationException($"{route} is not built");
}
