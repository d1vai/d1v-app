using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Edit, transfer and delete, each confirmed as on the Mac.</summary>
public static class ProjectActionDialogs
{
    private const string ExampleEmail = "name@example.com";
    private static readonly string[] Suggestions = ["📦", "🚀", "🌱", "🛍️", "📝", "📊", "🎨", "🎮", "🍞", "💬", "📅", "🧪"];

    private static string T(string key) => CloudStrings.T("Projects_" + key);

    public static Task<bool> EditAsync(FrameworkElement owner, ProjectActions actions, CloudProject project)
    {
        var name = new TextBox { Header = T("Edit_Name"), Text = project.Name };
        var summary = new TextBox { Header = T("Edit_Description"), Text = project.Summary, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 100 };
        var emoji = new TextBox { Header = T("Edit_Icon"), Text = project.Emoji ?? "", FontFamily = Ui.Emoji, MaxLength = 8, Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
        var picks = new D1V.Controls.WrapPanel();
        foreach (var candidate in Suggestions)
            picks.Children.Add(Ui.Button(candidate, (_, _) => emoji.Text = candidate));
        async Task<string?> Submit()
        {
            var description = summary.Text.ReplaceLineEndings("\n");
            if (!ProjectActions.CanSave(project, name.Text, description, emoji.Text)) return name.Text.Trim().Length == 0 ? T("Edit_NameRequired") : null;
            var result = await actions.SaveAsync(project, name.Text, description, emoji.Text);
            return result.Ok ? null : result.Error ?? "";
        }
        return Dialogs.FormAsync(owner, T("Edit_Title"), Ui.Column(10, name, summary, emoji, picks), T("Save"), Submit);
    }

    /// <summary>Asks for the new owner, confirms, then sends the request. True when it was sent.</summary>
    public static async Task<ActionResult?> TransferAsync(FrameworkElement owner, ProjectActions actions, CloudProject project)
    {
        var email = new TextBox { Header = T("Transfer_Email"), PlaceholderText = ExampleEmail };
        var form = Ui.Column(8, email, Ui.Text(T("Transfer_Hint"), 12, Ui.Palette.SecondaryText, wrap: true));
        if (!await Dialogs.FormAsync(owner, T("Transfer_Title"), form, T("Transfer_Continue"),
                () => Task.FromResult(ProjectActions.IsValidEmail(email.Text) ? null : T("Transfer_BadEmail")))) return null;
        var target = email.Text.Trim();
        if (!await Dialogs.ConfirmAsync(owner, CloudStrings.TF("Projects_Transfer_Confirm", project.DisplayName, target), T("Transfer_ConfirmDetail"),
                T("Transfer_Send"))) return null;
        return await actions.TransferAsync(project, target);
    }

    public static async Task<ActionResult?> DeleteAsync(FrameworkElement owner, ProjectActions actions, CloudProject project) =>
        await Dialogs.ConfirmAsync(owner, CloudStrings.TF("Projects_Delete_Confirm", project.DisplayName),
            T(project.IsDeviceDefault ? "Delete_DeviceDefault" : "Delete_Detail"), T("Delete_Button"))
            ? await actions.DeleteAsync(project)
            : null;
}
