using D1V.Controls;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>The project pages' dialogs.</summary>
public static class Dialogs
{
    private static ContentDialog Make(FrameworkElement owner, string title, object content, string primary) => new()
    {
        Title = title,
        Content = content,
        PrimaryButtonText = primary,
        CloseButtonText = CloudStrings.T("Projects_Cancel"),
        DefaultButton = ContentDialogButton.Close,
        XamlRoot = owner.XamlRoot,
        RequestedTheme = owner.ActualTheme,
    };

    /// <summary>Asks before a destructive or publishing action. Enter cancels.</summary>
    public static async Task<bool> ConfirmAsync(FrameworkElement owner, string title, string message, string primary)
    {
        if (owner.XamlRoot is null) return false;
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        return await UI.ShowDialogAsync(Make(owner, title, text, primary)) == ContentDialogResult.Primary;
    }

    /// <summary>
    /// A form. The primary button runs <paramref name="submit"/>; an error it returns is shown in
    /// the dialog, which stays open. True when it was submitted.
    /// </summary>
    public static async Task<bool> FormAsync(FrameworkElement owner, string title, UIElement form, string primary,
        Func<Task<string?>> submit, Action<ContentDialog>? prepare = null)
    {
        if (owner.XamlRoot is null) return false;
        var error = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error };
        var column = Ui.Column(12, form, error);
        column.MinWidth = 400;
        var dialog = Make(owner, title, new ScrollViewer { Content = column, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, primary);
        dialog.DefaultButton = ContentDialogButton.Primary;
        var submitted = false;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var deferral = args.GetDeferral();
            args.Cancel = true;
            AsyncHandler.Run(async () =>
            {
                try
                {
                    error.IsOpen = false;
                    dialog.IsPrimaryButtonEnabled = false;
                    if (await submit() is { } message)
                    {
                        error.Message = message;
                        error.IsOpen = message.Length > 0;
                        dialog.IsPrimaryButtonEnabled = true;
                    }
                    else
                    {
                        submitted = true;
                        args.Cancel = false;
                    }
                }
                finally
                {
                    deferral.Complete();
                }
            });
        };
        prepare?.Invoke(dialog);
        await UI.ShowDialogAsync(dialog);
        return submitted;
    }

    /// <summary>The plan's limit: offer the plans.</summary>
    public static async Task PlanLimitAsync(FrameworkElement owner, CloudContext context)
    {
        if (!await ConfirmAsync(owner, CloudStrings.T("Projects_LimitTitle"), CloudStrings.T("Projects_LimitMessage"),
                CloudStrings.T("Projects_ViewPlans"))) return;
        ShowPlans(context);
    }

    public static void ShowPlans(CloudContext context)
    {
        var route = new PlanRoute();
        if (CloudAreas.Find(route) is not null) context.Navigator.Push(route);
        else context.Shell.ShowSettings("account");
    }
}
