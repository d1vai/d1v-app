using System.ComponentModel;
using D1V.Core.Account;
using D1V.Core.Cloud;
using D1V.Workbench.Onboarding;

namespace D1V.Workbench.Cloud;

/// <summary>How a New Project attempt ended.</summary>
public abstract record CreateOutcome
{
    public sealed record Created(CloudProject Project) : CreateOutcome;
    /// <summary>The plan's project limit: offer the plans.</summary>
    public sealed record PlanLimit : CreateOutcome;
    public sealed record Failed(string Message) : CreateOutcome;
    /// <summary>Nothing to say: cancelled, or the session ended meanwhile.</summary>
    public sealed record Cancelled : CreateOutcome;
}

/// <summary>
/// The account's project list, one for the app (ProjectListStore.swift): windows and detail pages
/// share it. Kept in memory only, and dropped when the session ends. UI thread only.
/// </summary>
public sealed class ProjectsModel : INotifyPropertyChanged
{
    private readonly AccountStore _account;
    private List<CloudProject> _projects = [];
    private int _generation;
    private Task? _loading;

    public ProjectsModel(ProjectsApi api, AccountStore account)
    {
        Api = api;
        _account = account;
        account.SessionEnded += _ => Reset();
    }

    public ProjectsApi Api { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public CloudLoad State { get; private set; }
    public bool IsRefreshing => _loading is not null;
    /// <summary>Why the last load failed; also set when a refresh of a shown list failed.</summary>
    public string? Error { get; private set; }
    /// <summary>Newest first.</summary>
    public IReadOnlyList<CloudProject> Projects => _projects;
    public bool HasData => State == CloudLoad.Loaded;
    /// <summary>False at the plan's project limit, as far as the last loaded plan says.</summary>
    public bool CanCreate => _account.Membership?.CanCreateProject ?? true;

    public CloudProject? Find(string id) => _projects.FirstOrDefault(p => p.Id == id);

    /// <summary>Name, description or tag containing the query (ProjectListStore.filtered).</summary>
    public IReadOnlyList<CloudProject> Filtered(string? query)
    {
        var needle = (query ?? "").Trim();
        if (needle.Length == 0) return _projects;
        bool Has(string text) => text.Contains(needle, StringComparison.CurrentCultureIgnoreCase);
        return _projects.Where(p => Has(p.Name) || Has(p.Summary) || p.Tags.Any(Has)).ToList();
    }

    /// <summary>Loads once, or again with <paramref name="force"/>; concurrent calls share the request.</summary>
    public Task LoadAsync(bool force = false)
    {
        if (_loading is { } running) return running;
        if (!_account.IsSignedIn || (!force && State == CloudLoad.Loaded)) return Task.CompletedTask;
        var task = LoadCoreAsync(_generation);
        // It may have finished already (an answer without waiting).
        if (!task.IsCompleted) _loading = task;
        return task;
    }

    private async Task LoadCoreAsync(int generation)
    {
        if (State != CloudLoad.Loaded) State = CloudLoad.Loading;
        Error = null;
        Raise();
        // Let the caller record the task before it can finish.
        await Task.Yield();
        try
        {
            var list = await Api.ListAsync();
            if (generation != _generation) return;
            Set(list);
        }
        catch (AccountApiException e)
        {
            if (generation != _generation) return;
            if (!e.IsCancelled) Error = AccountStrings.Message(e);
            if (State != CloudLoad.Loaded) State = e.IsCancelled ? CloudLoad.Idle : CloudLoad.Failed;
        }
        finally
        {
            if (generation == _generation)
            {
                _loading = null;
                Raise();
            }
        }
    }

    /// <summary>Inserts or replaces a project (after creating or reading one). Before the list loaded, it waits for the list.</summary>
    public void Upsert(CloudProject project)
    {
        if (State != CloudLoad.Loaded || project.Id.Length == 0) return;
        Set([.. _projects.Where(p => p.Id != project.Id), project]);
        Raise();
    }

    /// <summary>Takes a deleted project out of the list.</summary>
    public void Remove(string id)
    {
        if (_projects.RemoveAll(p => p.Id == id) > 0) Raise();
    }

    public async Task<IReadOnlyList<ProjectTemplate>> TemplatesAsync()
    {
        try
        {
            return (await Api.TemplatesAsync()).Where(t => t.TemplateRepo.Length > 0)
                .OrderBy(t => t.Rank).ThenBy(t => t.Name, StringComparer.Ordinal).ToList();
        }
        catch (AccountApiException)
        {
            return []; // "Automatic" still works
        }
    }

    /// <summary>The Mac asks for at least three characters.</summary>
    public static bool IsValidPrompt(string? prompt) => (prompt ?? "").Trim().Length >= 3;

    public async Task<CreateOutcome> CreateAsync(string prompt, string? templateRepo)
    {
        if (!IsValidPrompt(prompt) || !_account.IsSignedIn) return new CreateOutcome.Cancelled();
        var generation = _generation;
        try
        {
            var project = await Api.CreateAsync(new CreateProjectRequest(prompt.Trim(), templateRepo));
            if (generation != _generation) return new CreateOutcome.Cancelled();
            Upsert(project);
            await _account.RefreshMembershipAsync();
            return new CreateOutcome.Created(project);
        }
        catch (AccountApiException e)
        {
            if (generation != _generation || e.IsCancelled) return new CreateOutcome.Cancelled();
            if (e.Kind is AccountErrorKind.ProjectLimitReached or AccountErrorKind.WorkspaceHoursExhausted)
            {
                await _account.RefreshMembershipAsync();
                return new CreateOutcome.PlanLimit();
            }
            return new CreateOutcome.Failed(AccountStrings.Message(e));
        }
    }

    public void Reset()
    {
        _generation++;
        _loading = null;
        _projects = [];
        State = CloudLoad.Idle;
        Error = null;
        Raise();
    }

    private void Set(IEnumerable<CloudProject> list)
    {
        _projects = list.OrderByDescending(p => p.UpdatedDate ?? DateTimeOffset.MinValue).ToList();
        State = CloudLoad.Loaded;
    }

    private void Raise() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
