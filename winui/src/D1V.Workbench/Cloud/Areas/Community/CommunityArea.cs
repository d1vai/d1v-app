using System.Runtime.CompilerServices;
using D1V.Core.Cloud;
using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Community;

/// <summary>Community (<c>CommunityRoute</c>, <c>CommunityPostRoute</c>, whose id is the post's slug, and <c>PublicUserRoute</c>).</summary>
public sealed class CommunityArea : ICloudArea
{
    private static readonly ConditionalWeakTable<CloudServices, CommunityModel> Models = [];

    public bool Handles(CloudRoute route) => route is CommunityRoute or CommunityPostRoute or PublicUserRoute;

    public UIElement Create(CloudRoute route, CloudContext context)
    {
        var model = Models.GetValue(context.Cloud, _ => new CommunityModel(new CommunityApi(context.Api), context.Account));
        return route switch
        {
            CommunityPostRoute post => new CommunityPostPage(context, model, post.PostId),
            PublicUserRoute user => new PublicUserPage(context, model, user.Slug),
            _ => new CommunityPage(context, model),
        };
    }
}
