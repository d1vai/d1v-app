using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Protocol;
using D1V.Core.Store;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Settings;

/// <summary>
/// A device asking to use this PC (CloudComputerRequestSheet.swift): who, the code to compare and what
/// it may do. Closing it answers nothing. Enter does not allow: the default button is Close, so a key on
/// its way elsewhere cannot let a device in.
/// </summary>
public static class CloudComputerRequestDialog
{
    private static string? _shown;

    /// <summary>Shows the waiting request, if any and no other dialog is open. Call on the UI thread.</summary>
    public static async Task PresentAsync(LocalRemoteControl remote, XamlRoot root, ElementTheme theme)
    {
        if (_shown is not null || remote.PresentedRequest is not { } request) return;
        _shown = request.RequestId;
        var p = D1VPalette.For(theme);
        var access = new RadioButtons { Header = ViewStrings.T("Cloud_Access"), MaxColumns = 1 };
        foreach (var level in CloudComputerText.Levels) access.Items.Add(CloudComputerText.Title(level));
        access.SelectedIndex = 1;
        var explanation = Ui.Text(CloudComputerText.Explanation(LocalRemoteAccess.Control), D1VTypography.Caption, p.SecondaryText, wrap: true);
        var warning = Ui.Text(ViewStrings.T("Cloud_FullWarning"), D1VTypography.Caption, p.Failure, wrap: true);
        warning.Visibility = Visibility.Collapsed;
        access.SelectionChanged += (_, _) =>
        {
            var level = CloudComputerText.Levels[Math.Max(access.SelectedIndex, 0)];
            explanation.Text = CloudComputerText.Explanation(level);
            warning.Visibility = level == LocalRemoteAccess.Full ? Visibility.Visible : Visibility.Collapsed;
        };
        var code = Ui.Text(CloudComputerText.Code(request.Code), 36, p.Text, mono: true, selectable: true);
        code.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetName(code, string.Join(' ', request.Code.ToCharArray()));
        var body = Ui.Column(8,
            request.Model.Length > 0 && request.Model != request.Name ? Ui.Text(request.Model, D1VTypography.Caption, p.SecondaryText) : null,
            code,
            Ui.Text(CloudComputerText.Compare(request), D1VTypography.Caption, p.SecondaryText, wrap: true),
            access, explanation, warning,
            remote.Error is { } error ? Ui.Text(error, D1VTypography.Caption, p.Failure, wrap: true) : null);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme,
            Title = ViewStrings.TF("Cloud_WantsControl", request.Name),
            Content = body,
            PrimaryButtonText = ViewStrings.T("Cloud_Allow"),
            SecondaryButtonText = ViewStrings.T("Cloud_DontAllow"),
            CloseButtonText = ViewStrings.T("Cloud_Later"),
            DefaultButton = ContentDialogButton.Close,
        };
        // Answered elsewhere or expired while open: the dialog goes away.
        Action changed = () =>
        {
            if (remote.Requests.All(r => r.RequestId != request.RequestId)) dialog.DispatcherQueue.TryEnqueue(() => dialog.Hide());
        };
        var shown = false;
        dialog.Opened += (_, _) => shown = true;
        remote.Changed += changed;
        try
        {
            var result = await D1V.Controls.UI.ShowDialogAsync(dialog);
            // Another dialog was open: it is offered again on the next change.
            if (!shown) return;
            var waiting = remote.Requests.Any(r => r.RequestId == request.RequestId);
            if (waiting && result == ContentDialogResult.Primary)
                await remote.RespondAsync(request.RequestId, true, CloudComputerText.Levels[Math.Max(access.SelectedIndex, 0)]);
            else if (waiting && result == ContentDialogResult.Secondary)
                await remote.RespondAsync(request.RequestId, false);
            else if (waiting)
                remote.Dismiss(request.RequestId);
        }
        finally
        {
            remote.Changed -= changed;
            _shown = null;
        }
        if (remote.PresentedRequest is { } next && next.RequestId != request.RequestId) await PresentAsync(remote, root, theme);
    }
}
