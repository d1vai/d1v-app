using D1V.Core.Cloud;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Editing, deleting and transferring a project (ProjectOverviewView.swift).</summary>
public sealed class ProjectActions(ProjectsModel list)
{
    public static bool CanSave(CloudProject project, string name, string summary, string emoji) =>
        name.Trim().Length > 0 && (name.Trim() != project.Name || summary.Trim() != project.Summary || emoji != (project.Emoji ?? ""));

    public static bool IsValidEmail(string email)
    {
        var text = email.Trim();
        var parts = text.Split('@');
        return parts.Length == 2 && parts[0].Length > 0 && parts[1].Contains('.') && !text.Contains(' ');
    }

    public Task<ActionResult> SaveAsync(CloudProject project, string name, string summary, string emoji) => ActionResult.RunAsync(async () =>
    {
        var updated = await list.Api.UpdateAsync(project.Id, name.Trim(), summary.Trim(), emoji)
            ?? await list.Api.ProjectAsync(project.Id);
        if (updated.Id == project.Id) list.Upsert(updated);
    });

    /// <summary>The caller has asked the user to confirm.</summary>
    public Task<ActionResult> DeleteAsync(CloudProject project) => ActionResult.RunAsync(async () =>
    {
        await list.Api.DeleteAsync(project.Id);
        list.Remove(project.Id);
    });

    /// <summary>Sends a transfer request; the project stays the user's until it is accepted.</summary>
    public Task<ActionResult> TransferAsync(CloudProject project, string email) =>
        ActionResult.RunAsync(() => list.Api.TransferAsync(project.Id, email.Trim()));
}
