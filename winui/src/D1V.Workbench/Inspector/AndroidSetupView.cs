using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Android;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Inspector;

/// <summary>
/// Shown in place of the screen while something is missing: what that is, one button that installs
/// it, and the way to an SDK D1V did not find (AndroidSetupView.swift). Nothing is downloaded
/// before the user accepts Google's licences in <see cref="AskAsync"/>.
/// </summary>
internal sealed partial class AndroidSetupView : UserControl
{
    private readonly AndroidFeed _feed;
    private readonly AndroidInstaller _installer;
    private readonly WorkbenchServices _services;
    private readonly IWorkbenchNavigator _navigator;
    private AndroidInstallPlan? _asked;
    private ProgressBar? _progress;
    private TextBlock? _amount;
    private string? _built;
    private bool _wrongFolder, _listening;

    public AndroidSetupView(AndroidFeed feed, AndroidInstaller installer, WorkbenchServices services, IWorkbenchNavigator navigator)
    {
        _feed = feed;
        _installer = installer;
        _services = services;
        _navigator = navigator;
        IsTabStop = false;
    }

    public void Listen(bool listen)
    {
        if (listen == _listening) return;
        _listening = listen;
        if (listen) _installer.Changed += OnInstallerChanged;
        else _installer.Changed -= OnInstallerChanged;
    }

    private void OnInstallerChanged() => DispatcherQueue.TryEnqueue(Apply);

    public void Apply()
    {
        var phase = _installer.Phase;
        if (_listening && phase.Step == AndroidInstallStep.Done)
        {
            _installer.Cancel();
            _feed.Restart(startingDevice: true);
            return;
        }
        var key = $"{phase.Step}|{phase.Component}|{phase.Failure?.Error}|{string.Join(',', _feed.Missing.Order())}|{_feed.Supported}|{_wrongFolder}|{_asking}";
        if (key != _built)
        {
            _built = key;
            Content = Build(phase);
        }
        if (phase.Step == AndroidInstallStep.Downloading && _progress is not null)
        {
            _progress.Value = phase.Total > 0 ? 100.0 * Math.Min(phase.Received, phase.Total) / phase.Total : 0;
            _amount!.Text = ViewStrings.TF("Android_Downloading", Size(phase.Received), Size(phase.Total));
        }
        if (_listening && XamlRoot is not null && Visibility == Visibility.Visible && phase is { Step: AndroidInstallStep.Ready, Plan: { } plan } && !ReferenceEquals(plan, _asked))
        {
            _asked = plan;
            // Nothing to agree to when only the device is missing.
            if (plan.Licenses.Count == 0) _installer.Install([]);
            else AsyncHandler.Run(() => AskAsync(plan));
        }
    }

    private bool _asking;

    private async Task AskAsync(AndroidInstallPlan plan)
    {
        var p = Ui.PaletteOf(this);
        var intro = Ui.Text(ViewStrings.TF("Android_LicenseIntro", Size(plan.DownloadSize), plan.Root), D1VTypography.Caption + 1, p.SecondaryText, wrap: true);
        var text = new TextBlock
        {
            Text = string.Join("\n\n\n", plan.Licenses.Select(l => l.Text)), TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true, FontSize = 12,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = ViewStrings.T("Android_LicenseTitle"),
            Content = Ui.Column(12, intro, new ScrollViewer { Content = text, Height = 300, Padding = new Thickness(0, 0, 12, 0) }),
            PrimaryButtonText = ViewStrings.T("Android_Agree"), CloseButtonText = ViewStrings.T("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        // The pane behind the license shows no button for the thing already on screen.
        _asking = true;
        Apply();
        ContentDialogResult result;
        try { result = await UI.ShowDialogAsync(dialog); }
        finally
        {
            _asking = false;
            Apply();
        }
        // A plan that was cancelled or replaced meanwhile is not the one agreed to.
        if (!ReferenceEquals(_installer.Phase.Plan, plan)) return;
        if (result == ContentDialogResult.Primary) _installer.Install(plan.Licenses.Select(l => l.Id).ToArray());
        else _installer.Cancel();
    }

    private static string Size(long bytes) => bytes >= 1_000_000_000
        ? $"{bytes / 1e9:0.0} GB" : $"{bytes / 1e6:0} MB";

    private FrameworkElement Build(AndroidInstallPhase phase)
    {
        var p = Ui.PaletteOf(this);
        TextBlock Line(string text, bool caption = false, bool strong = false) =>
            Ui.Text(text, caption ? D1VTypography.Caption : D1VTypography.RowTitle, caption ? p.SecondaryText : p.Text,
                strong ? D1VTypography.Medium : null, wrap: true);

        var column = Ui.Column(14,
            Ui.Icon("\uE8EA", 28, p.SecondaryText),
            Line(ViewStrings.T("Android_SetupTitle"), strong: true),
            Line(ViewStrings.T("Android_SetupDetail"), caption: true));
        _progress = null;
        _amount = null;
        if (!_feed.Supported)
        {
            column.Children.Add(Line(ViewStrings.T("Android_Unsupported")));
        }
        else
        {
            var parts = Ui.Column(8);
            foreach (var part in Enum.GetValues<AndroidComponent>())
            {
                var missing = _feed.Missing.Contains(part);
                var active = missing && (phase.Component == part && phase.Step is AndroidInstallStep.Downloading or AndroidInstallStep.Unpacking
                    || part == AndroidComponent.Device && phase.Step == AndroidInstallStep.CreatingDevice);
                FrameworkElement mark = active ? new ProgressRing { IsActive = true, Width = 16, Height = 16 }
                    : Ui.Icon(missing ? "\uEA3A" : "\uE73E", 14, missing ? p.TertiaryText : p.Success);
                var row = Ui.Columns("20,*", 10, mark, Ui.Column(1,
                    Line(ViewStrings.T("Android_" + part)), Line(ViewStrings.T("Android_" + part + "Detail"), caption: true)));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row,
                    ViewStrings.T("Android_" + part) + ", " + ViewStrings.T(missing ? "Android_NotInstalled" : "Android_Installed"));
                parts.Children.Add(row);
            }
            column.Children.Add(Ui.Card(parts, p));
            column.Children.Add(Action(phase, p, Line));
        }
        column.Children.Add(Ui.Divider(p));
        var choose = Ui.Button(ViewStrings.T("Android_ChooseFolder"), (_, _) => AsyncHandler.Run(ChooseFolderAsync));
        choose.IsEnabled = !phase.Busy;
        column.Children.Add(Ui.Column(6, Line(ViewStrings.T("Android_HaveSdk"), strong: true), Line(ViewStrings.T("Android_HaveSdkDetail"), caption: true), choose,
            _wrongFolder ? Ui.Text(ViewStrings.T("Android_WrongFolder"), D1VTypography.Caption, p.Failure, wrap: true) : null));
        column.MaxWidth = 440;
        column.Padding = new Thickness(20);
        return new ScrollViewer { Content = column };
    }

    private FrameworkElement Action(AndroidInstallPhase phase, D1VPalette p, Func<string, bool, bool, TextBlock> line)
    {
        switch (phase.Step)
        {
            case AndroidInstallStep.Preparing:
                return Ui.Row(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, line(ViewStrings.T("Android_Checking"), true, false));
            case AndroidInstallStep.Ready:
                // Behind the license dialog, or back from another tab before answering: nothing is
                // running, so no spinner, only the way back to the license.
                return _asking ? Ui.Column(0)
                    : Ui.Button(ViewStrings.T("Android_ReadLicense"), (_, _) => { _asked = null; Apply(); });
            case AndroidInstallStep.Downloading:
                _progress = new ProgressBar { Maximum = 100 };
                _amount = line("", true, false);
                return Ui.Column(6, _progress, _amount, Ui.Button(ViewStrings.T("Common_Cancel"), (_, _) => _installer.Cancel()),
                    line(ViewStrings.T("Android_Background"), true, false));
            case AndroidInstallStep.Unpacking or AndroidInstallStep.CreatingDevice:
                return Ui.Row(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, line(ViewStrings.T("Android_Installing"), true, false));
            case AndroidInstallStep.Failed:
                var error = phase.Failure!;
                var message = error.Error == AndroidInstallError.Space
                    ? ViewStrings.TF("Android_ErrorSpace", Size(error.Needed), Size(error.Available))
                    : ViewStrings.T($"Android_Error{error.Error}");
                return Ui.Column(8, Ui.Text(message, D1VTypography.RowTitle, p.Failure, wrap: true),
                    Ui.Button(ViewStrings.T("Android_TryAgain"), (_, _) => _installer.Prepare(), accent: true),
                    new HyperlinkButton { Content = ViewStrings.T("Android_Studio"), NavigateUri = new Uri("https://developer.android.com/studio") });
            default:
                var deviceOnly = _feed.Missing.Count == 1 && _feed.Missing.Contains(AndroidComponent.Device);
                return Ui.Column(6,
                    Ui.Button(ViewStrings.T(deviceOnly ? "Android_CreateDevice" : "Android_Install"), (_, _) => _installer.Prepare(), accent: true),
                    _feed.Missing.Contains(AndroidComponent.SystemImage) ? line(ViewStrings.T("Android_DownloadNote"), true, false) : null);
        }
    }

    private async Task ChooseFolderAsync()
    {
        if (await _services.Picker.PickFolderAsync(_navigator.WindowHandle) is not { } folder) return;
        _wrongFolder = !_feed.ChooseFolder(folder);
        if (!_wrongFolder) _installer.Cancel();
        Apply();
    }
}
