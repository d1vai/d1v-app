using System.ComponentModel;
using D1V.Core.Account;
using D1V.Core.Cloud;
using D1V.Workbench.Onboarding;

namespace D1V.Workbench.Cloud;

/// <summary>
/// One project's page (ProjectDetailStore.swift): the project, shown at once from the list and
/// read again from the server, and its deployments. Tabs share it. UI thread only.
/// </summary>
public sealed class ProjectDetailModel : INotifyPropertyChanged
{
    private readonly ProjectsModel _list;
    private bool _loadingProject;
    private bool _loadingDeployments;

    public ProjectDetailModel(ProjectsModel list, string projectId)
    {
        _list = list;
        ProjectId = projectId;
        Project = list.Find(projectId);
    }

    public string ProjectId { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public CloudProject? Project { get; private set; }
    /// <summary>Why the project could not be read, when there is nothing to show.</summary>
    public string? Error { get; private set; }
    public CloudLoad DeploymentsState { get; private set; }
    public IReadOnlyList<CloudDeployment> Deployments { get; private set; } = [];
    public bool HasData => Project is not null;

    public Task LoadAsync() => Task.WhenAll(LoadProjectAsync(), LoadDeploymentsAsync());

    private async Task LoadProjectAsync()
    {
        if (_loadingProject) return;
        _loadingProject = true;
        Error = null;
        Raise();
        try
        {
            var fresh = await _list.Api.ProjectAsync(ProjectId);
            if (fresh.Id == ProjectId)
            {
                Project = fresh;
                _list.Upsert(fresh);
            }
        }
        catch (AccountApiException e)
        {
            if (Project is null && !e.IsCancelled) Error = AccountStrings.Message(e);
        }
        finally
        {
            _loadingProject = false;
            Raise();
        }
    }

    private async Task LoadDeploymentsAsync()
    {
        if (_loadingDeployments) return;
        _loadingDeployments = true;
        if (DeploymentsState != CloudLoad.Loaded) DeploymentsState = CloudLoad.Loading;
        Raise();
        try
        {
            Deployments = await _list.Api.DeploymentsAsync(ProjectId);
            DeploymentsState = CloudLoad.Loaded;
        }
        catch (AccountApiException e)
        {
            if (DeploymentsState != CloudLoad.Loaded) DeploymentsState = e.IsCancelled ? CloudLoad.Idle : CloudLoad.Failed;
        }
        finally
        {
            _loadingDeployments = false;
            Raise();
        }
    }

    private void Raise() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
