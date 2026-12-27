using D1V.Core.Cloud;

namespace D1V.Workbench.Cloud;

/// <summary>The sections of a project's page (ProjectSection on the Mac, plus Chat and Terminal). The order is the tabs' order.</summary>
public enum ProjectTab { Overview, Chat, Terminal, Deployments, Environment, Domains, Database, Analytics, Storage, Payments, Repository }

/// <summary>
/// A cloud page. Every route the cloud areas need is declared here, so that building an area does
/// not mean editing this file (see winui/docs/CLOUD-PAGES.md).
/// </summary>
public abstract record CloudRoute
{
    /// <summary>The same place on d1v.ai, for pages the app does not show itself.</summary>
    public abstract Uri WebUrl { get; }
}

public sealed record ProjectsRoute : CloudRoute
{
    public override Uri WebUrl => new("https://www.d1v.ai/dashboard");
}

public sealed record ProjectRoute(string ProjectId, ProjectTab Tab = ProjectTab.Overview) : CloudRoute
{
    public override Uri WebUrl => CloudLinks.ProjectPage(ProjectId, WebSection(Tab));

    /// <summary>The path component of the tab's page on the website (ProjectSection.webPath).</summary>
    public static string WebSection(ProjectTab tab) => tab switch
    {
        ProjectTab.Chat => "chat",
        ProjectTab.Deployments => "deploy",
        ProjectTab.Environment => "api",
        ProjectTab.Domains => "domains",
        ProjectTab.Database => "database",
        ProjectTab.Analytics => "analytics",
        ProjectTab.Storage => "storage",
        ProjectTab.Payments => "payment",
        ProjectTab.Repository => "github",
        _ => "overview",
    };
}

public sealed record CommunityRoute : CloudRoute
{
    public override Uri WebUrl => new("https://www.d1v.ai/community");
}

public sealed record CommunityPostRoute(string PostId) : CloudRoute
{
    public override Uri WebUrl => new("https://www.d1v.ai/community");
}

public sealed record PublicUserRoute(string Slug) : CloudRoute
{
    public override Uri WebUrl => new("https://www.d1v.ai/community");
}

/// <summary>A cloud shell: of a project, or of the account's workspace (null).</summary>
public sealed record TerminalRoute(string? ProjectId = null) : CloudRoute
{
    public override Uri WebUrl => ProjectId is null ? new("https://www.d1v.ai/dashboard") : CloudLinks.ProjectPage(ProjectId);
}

/// <summary>Plan and usage.</summary>
public sealed record PlanRoute : CloudRoute
{
    public override Uri WebUrl => new("https://www.d1v.ai/dashboard");
}

public sealed record AccountRoute : CloudRoute
{
    public override Uri WebUrl => new("https://www.d1v.ai/dashboard");
}
