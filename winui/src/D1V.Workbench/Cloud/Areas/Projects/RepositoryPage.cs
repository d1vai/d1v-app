using D1V.Controls;
using D1V.Controls.Diff;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Branches, commits and a commit's changes (RepositoryView.swift).</summary>
public sealed partial class RepositoryPage : TabPage
{
    private readonly Loader<IReadOnlyList<RepoBranch>> _branches;
    private readonly ComboBox _picker = new() { MinWidth = 220 };
    private Loader<IReadOnlyList<RepoCommit>>? _commits;
    private Loader<IReadOnlyList<CommitFile>>? _files;
    private RepoCommit? _commit;

    public RepositoryPage(CloudContext context) : base(context)
    {
        _branches = new Loader<IReadOnlyList<RepoBranch>>(() => Api.BranchesAsync());
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_picker, T("Repo_Branch"));
        _picker.SelectionChanged += (_, _) =>
        {
            if (_picker.SelectedItem is string branch) ShowBranch(branch);
        };
        Toolbar = Buttons(_picker, Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh()),
            Ui.Button(CloudStrings.T("Cloud_OpenOnWeb"), (_, _) => Context.Shell.OpenWeb(CloudLinks.ProjectPage(Model.ProjectId, "github"))));
    }

    protected override void Start()
    {
        _branches.Changed += OnBranches;
        if (_branches.Value is null) Refresh();
    }

    protected override void Stop() => _branches.Changed -= OnBranches;

    public override void Refresh() => AsyncHandler.Run(_files is { } files ? files.LoadAsync : _commits is { } commits ? commits.LoadAsync : _branches.LoadAsync);

    private void OnBranches()
    {
        if (_branches.Value is { } list && !_branches.IsLoading)
        {
            var names = list.Select(b => b.Name).ToList();
            var current = _picker.SelectedItem as string ?? Model.Project?.CurrentBranch;
            _picker.Items.Clear();
            foreach (var name in names) _picker.Items.Add(name);
            if (names.Count > 0) _picker.SelectedItem = current is not null && names.Contains(current) ? current : names[0];
        }
        Render();
    }

    private void ShowBranch(string branch)
    {
        _commit = null;
        _files = null;
        var commits = _commits = new Loader<IReadOnlyList<RepoCommit>>(() => Api.CommitsAsync(branch));
        commits.Changed += () => { if (_commits == commits) Render(); };
        AsyncHandler.Run(commits.LoadAsync);
    }

    private void ShowCommit(RepoCommit commit)
    {
        _commit = commit;
        var files = _files = new Loader<IReadOnlyList<CommitFile>>(() => Api.CommitFilesAsync(commit.Sha));
        files.Changed += () => { if (_files == files) Render(); };
        Render();
        AsyncHandler.Run(files.LoadAsync);
    }

    protected override UIElement Body()
    {
        if (_commit is { } commit) return Changes(commit);
        if (Waiting(_branches) is { } waiting) return waiting;
        if (_branches.Value!.Count == 0 || _commits is null) return Ui.EmptyState("\uE8EE", T("Repo_Empty"), null, P);
        if (Waiting(_commits) is { } loading) return loading;
        var column = Ui.Column(8);
        if (_commits.Value!.Count == 0) column.Children.Add(Note(T("Repo_NoCommits")));
        foreach (var item in _commits.Value!)
            column.Children.Add(Ui.Card(Row(Ui.Column(2, Ui.Text(item.Title, 13, P.Text, D1VTypography.Medium, wrap: true, maxLines: 2),
                    Ui.Text(string.Join(" · ", new[] { item.ShortSha, item.Author, CloudDates.Parse(item.Date) is { } d ? ProjectText.Relative(d, DateTimeOffset.Now) : null }
                        .Where(s => !string.IsNullOrEmpty(s))), 12, P.SecondaryText)),
                Ui.Button(T("Repo_Changes"), (_, _) => ShowCommit(item))), P));
        return column;
    }

    private UIElement Changes(RepoCommit commit)
    {
        var column = Ui.Column(10,
            Buttons(Ui.Button(CloudStrings.T("Cloud_Back"), (_, _) => { _commit = null; _files = null; Render(); }),
                Ui.Button(T("Repo_CopySha"), (_, _) => Ui.CopyText(commit.Sha), glyph: Glyph.Copy)),
            Ui.Text(commit.Message.Trim(), 13, P.Text, wrap: true, selectable: true));
        if (Waiting(_files!) is { } waiting) column.Children.Add(waiting);
        else
            foreach (var file in _files!.Value!)
            {
                column.Children.Add(Ui.Text($"{file.Filename}  +{file.Additions} −{file.Deletions}", 12, P.Text, D1VTypography.Medium, mono: true, wrap: true));
                column.Children.Add(string.IsNullOrEmpty(file.Patch)
                    ? Note(T("Repo_NoPatch"))
                    : new DiffView { IsCompact = true, MaxViewHeight = 360, DiffText = file.Patch });
            }
        return column;
    }
}
