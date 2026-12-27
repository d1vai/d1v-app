using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Account;

/// <summary>Plan and account (<c>PlanRoute</c>, <c>AccountRoute</c>); until then Settings, Account shows them. Not built yet: the frame offers it on d1v.ai (winui/docs/CLOUD-PAGES.md).</summary>
public sealed class AccountArea : ICloudArea
{
    public bool Handles(CloudRoute route) => false;

    public UIElement Create(CloudRoute route, CloudContext context) => throw new InvalidOperationException($"{route} is not built");
}
