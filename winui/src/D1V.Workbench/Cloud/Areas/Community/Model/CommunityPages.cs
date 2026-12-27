using System.Globalization;
using D1V.Core.Cloud;

namespace D1V.Workbench.Cloud;

/// <summary>Sharing one of the user's projects, or updating its post (PublishPostSheet.swift).</summary>
public sealed class ShareProjectModel(CommunityApi api, IReadOnlyList<CloudProject> projects)
{
    private int _selection;

    public IReadOnlyList<CloudProject> Projects { get; } =
        projects.Where(p => !p.Status.Equals("archived", StringComparison.OrdinalIgnoreCase)).ToList();
    public string ProjectId { get; private set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public bool Publish { get; set; } = true;
    public CommunityPost? Existing { get; private set; }
    public bool IsChecking { get; private set; }

    public bool CanSave => ProjectId.Length > 0 && !IsChecking && Title.Trim().Length >= 2;

    /// <summary>Fills the fields from the project's post when it has one, else from the project.</summary>
    public async Task SelectAsync(string projectId)
    {
        var selection = ++_selection;
        ProjectId = projectId;
        Existing = null;
        var project = Projects.FirstOrDefault(p => p.Id == projectId);
        if (project is null) { IsChecking = false; return; }
        IsChecking = true;
        CommunityPost? post = null;
        await CloudAction.RunAsync(async () => post = await api.PostForProjectAsync(projectId));
        if (selection != _selection) return;
        IsChecking = false;
        Existing = post;
        Title = post?.Title ?? project.Name;
        Summary = post?.Summary ?? project.Summary;
        Publish = post?.IsPublished ?? true;
    }

    public async Task<string?> SaveAsync() => CanSave
        ? await CloudAction.RunAsync(() => api.UpsertPostAsync(ProjectId, Title.Trim(), Summary.Trim(), Publish))
        : "";
}

/// <summary>A public profile with its activity (PublicUserView.swift).</summary>
public sealed class PublicUserModel(CommunityModel community, string slug)
{
    public string Slug { get; } = slug;
    public CloudRemote<PublicUser> User { get; } = new();
    public CloudRemote<IReadOnlyList<ActivityDay>> Activity { get; } = new();

    public IReadOnlyList<CommunityPost> SharedPosts => (community.Posts.Value ?? [])
        .Where(p => p.IsPublished && p.AuthorSlug == Slug).ToList();

    public Task LoadAsync() => Task.WhenAll(
        User.LoadAsync(() => community.Api.PublicUserAsync(Slug)),
        Activity.LoadAsync(() => community.Api.PromptActivityAsync(Slug)),
        community.LoadAsync(CommunitySection.Posts, ""));

    /// <summary>Sunday-first weeks; null pads the first and last week.</summary>
    public static IReadOnlyList<int?[]> Weeks(IReadOnlyList<ActivityDay> days)
    {
        var weeks = new List<int?[]>();
        var week = new int?[7];
        var filled = false;
        foreach (var day in days)
        {
            if (!DateOnly.TryParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            var weekday = (int)date.DayOfWeek;
            if (weekday == 0 && filled)
            {
                weeks.Add(week);
                week = new int?[7];
            }
            week[weekday] = day.Count;
            filled = true;
        }
        if (filled) weeks.Add(week);
        return weeks;
    }
}
