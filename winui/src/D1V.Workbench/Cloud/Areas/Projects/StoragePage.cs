using D1V.Controls;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Managed file storage: its state and files (StorageView). Downloading is on d1v.ai.</summary>
public sealed partial class StoragePage : TabPage
{
    private readonly Loader<StorageState> _state;
    private bool _activating;

    public StoragePage(CloudContext context) : base(context)
    {
        _state = new Loader<StorageState>(() => Api.StorageAsync());
        Toolbar = Buttons(Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh()),
            Ui.Button(CloudStrings.T("Cloud_OpenOnWeb"), (_, _) => Context.Shell.OpenWeb(CloudLinks.ProjectPage(Model.ProjectId, "storage"))));
    }

    protected override void Start()
    {
        _state.Changed += Render;
        if (_state.Value is null) Refresh();
    }

    protected override void Stop() => _state.Changed -= Render;

    public override void Refresh() => AsyncHandler.Run(_state.LoadAsync);

    protected override UIElement Body()
    {
        if (Waiting(_state) is { } waiting) return waiting;
        var state = _state.Value!;
        if (!state.IsReady) return Activation("Storage", ActivateAsync, _activating);
        var files = state.Files.Select(f => (UIElement?)Row(
            Ui.Column(2, Ui.Text(f.Name, 13, P.Text, wrap: true),
                Ui.Text(string.Join(" · ", new[] { f.Size is { } size ? Size(size) : null, f.MimeType.Length > 0 ? f.MimeType : null }.Where(s => s is not null)), 12, P.SecondaryText)),
            Ui.Button(T("Delete"), (_, _) => AsyncHandler.Run(() => DeleteAsync(f))))).ToList();
        if (files.Count == 0) files.Add(Note(T("Storage_Empty")));
        return Ui.Column(12,
            _state.Error is { } error ? CloudUi.Notice(error, InfoBarSeverity.Warning) : null,
            state.Writable ? null : CloudUi.Notice(T("Storage_ReadOnly"), InfoBarSeverity.Warning),
            state.StoredBytes is { } stored ? Note(TF("Storage_Used", Size(stored))) : null,
            CloudUi.Section(T("Storage_Files"), P, [.. files]));
    }

    private static string Size(double bytes) => bytes >= 1_048_576 ? $"{bytes / 1_048_576:N1} MB" : $"{Math.Ceiling(bytes / 1024):N0} KB";

    private async Task DeleteAsync(StorageFile file)
    {
        if (!await Dialogs.ConfirmAsync(this, TF("Storage_DeleteConfirm", file.Name), T("Storage_DeleteDetail"), T("Delete"))) return;
        if (Report(await ActionResult.RunAsync(() => Api.DeleteStorageFileAsync(file.Id)), T("Deleted"))) await _state.LoadAsync();
    }

    private async Task ActivateAsync()
    {
        if (_activating) return;
        _activating = true;
        Render();
        var result = await ActionResult.RunAsync(() => Api.EnableStorageAsync());
        _activating = false;
        if (Report(result)) await _state.LoadAsync();
        Render();
    }
}
