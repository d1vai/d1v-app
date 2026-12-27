using D1V.Core.Cloud;
using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Account;

/// <summary>Plan and usage (<c>PlanRoute</c>) and the account (<c>AccountRoute</c>). Nothing here takes payment.</summary>
public sealed class AccountArea : ICloudArea
{
    public bool Handles(CloudRoute route) => route is PlanRoute or AccountRoute;

    public UIElement Create(CloudRoute route, CloudContext context)
    {
        var api = new AccountPagesApi(context.Api);
        return route is PlanRoute ? new PlanPage(context, api) : new AccountPage(context, api);
    }
}
