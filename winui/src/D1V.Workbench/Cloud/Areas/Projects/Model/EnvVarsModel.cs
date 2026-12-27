using D1V.Core.Cloud;

namespace D1V.Workbench.Cloud.Areas.Projects;

public sealed record EnvLists(IReadOnlyList<ProjectEnvVar> Dev, IReadOnlyList<ProjectEnvVar> Prod);

/// <summary>
/// A project's environment variables (EnvVarsView.swift). Values are masked until revealed;
/// development values are read in clear only then, and production ones never.
/// </summary>
public sealed class EnvVarsModel
{
    private readonly ProjectDetailApi _api;
    private readonly HashSet<long> _revealed = [];
    private Dictionary<long, string>? _plain;

    public EnvVarsModel(ProjectDetailApi api)
    {
        _api = api;
        List = new Loader<EnvLists>(async () =>
        {
            var dev = api.EnvVarsAsync(EnvScope.Dev);
            var prod = api.EnvVarsAsync(EnvScope.Prod);
            await Task.WhenAll(dev, prod);
            return new EnvLists(await dev, await prod);
        });
    }

    public ProjectDetailApi Api => _api;
    public Loader<EnvLists> List { get; }

    public bool IsRevealed(ProjectEnvVar v) => _revealed.Contains(v.Id);

    /// <summary>What a row shows: dots until revealed, then what the server lets us see.</summary>
    public string Display(ProjectEnvVar v)
    {
        if (!IsRevealed(v)) return SecretText.Mask;
        if (!v.IsMasked) return v.Value;
        if (_plain?.TryGetValue(v.Id, out var plain) == true) return plain;
        return string.IsNullOrWhiteSpace(v.ValuePreview) ? SecretText.Mask : v.ValuePreview.Trim();
    }

    /// <summary>Forgets revealed values and reads the lists again.</summary>
    public Task ReloadAsync()
    {
        Hide();
        return List.LoadAsync();
    }

    public void Hide()
    {
        _revealed.Clear();
        _plain = null;
    }

    public async Task<ActionResult> ToggleRevealAsync(ProjectEnvVar v)
    {
        if (_revealed.Remove(v.Id)) return ActionResult.Done;
        _revealed.Add(v.Id);
        return v.Scope == EnvScope.Dev && v.IsMasked ? await LoadPlainAsync() : ActionResult.Done;
    }

    /// <summary>A development value in clear, for copying; null when it cannot be had.</summary>
    public async Task<string?> ValueAsync(ProjectEnvVar v)
    {
        if (!v.IsMasked) return v.Value;
        if (v.Scope != EnvScope.Dev) return null;
        await LoadPlainAsync();
        return _plain?.GetValueOrDefault(v.Id);
    }

    private Task<ActionResult> LoadPlainAsync() => ActionResult.RunAsync(async () =>
    {
        _plain ??= (await _api.EnvVarsAsync(EnvScope.Dev, showValues: true)).Where(v => !v.IsMasked)
            .GroupBy(v => v.Id).ToDictionary(g => g.Key, g => g.Last().Value);
    });

    public static bool CanSave(bool isNew, string key, string value) => !isNew || (Core.Options.DotEnv.IsValidKey(key) && value.Length > 0);

    /// <summary>Names are upper case with underscores (the editor's rule).</summary>
    public static string CleanKey(string key) => key.ToUpperInvariant().Replace(' ', '_');

    /// <summary>Adds (null <paramref name="existing"/>) or changes a variable. An empty value keeps the current one.</summary>
    public Task<ActionResult> SaveAsync(ProjectEnvVar? existing, EnvScope scope, string key, string value, string description, bool sensitive) =>
        Change(() => existing is null
            ? _api.CreateEnvVarAsync(scope, key, value, description.Trim(), sensitive)
            : _api.UpdateEnvVarAsync(existing.Scope, existing.Id, value.Length == 0 ? null : value, description.Trim(), sensitive));

    public Task<ActionResult> DeleteAsync(ProjectEnvVar v) => Change(() => _api.DeleteEnvVarAsync(v.Scope, v.Id));

    public async Task<(ActionResult Result, EnvImportResult? Counts)> ImportAsync(EnvScope scope, string content, bool overwrite)
    {
        EnvImportResult? counts = null;
        var result = await Change(async () => counts = await _api.ImportEnvAsync(scope, content, overwrite));
        return (result, counts);
    }

    private async Task<ActionResult> Change(Func<Task> change)
    {
        var result = await ActionResult.RunAsync(change);
        if (result.Ok) await ReloadAsync();
        return result;
    }
}
