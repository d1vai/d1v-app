using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Community;

/// <summary>Sharing a project. Nothing is sent until the button is pressed.</summary>
internal static class ShareProjectDialog
{
    public static async Task<bool> ShowAsync(FrameworkElement owner, ShareProjectModel model)
    {
        var p = Ui.Palette;
        var project = new ComboBox { Header = CloudStrings.T("Community_Project"), PlaceholderText = CloudStrings.T("Community_ChooseProject"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var item in model.Projects) project.Items.Add(item.DisplayName);
        var state = Ui.Text("", 12, p.SecondaryText, wrap: true);
        var title = new TextBox { Header = CloudStrings.T("Community_PostTitle") };
        var summary = new TextBox { Header = CloudStrings.T("Community_PostSummary"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90 };
        var publish = new CheckBox { Content = CloudStrings.T("Community_Visible"), IsChecked = true };
        var footer = Ui.Text(CloudStrings.T("Community_VisibleDetail"), 12, p.SecondaryText, wrap: true);

        var saved = false;
        CloudFormDialog? dialog = null;
        dialog = new CloudFormDialog(owner, CloudStrings.T("Community_Share"), CloudStrings.T("Community_Publish"),
            [project, state, title, summary, publish, footer], () => model.CanSave, SubmitAsync);
        async Task<string?> SubmitAsync()
        {
            var error = await model.SaveAsync();
            saved = error is null;
            return error;
        }
        void Button() => dialog.PrimaryButtonText = CloudStrings.T(model.Publish ? "Community_Publish" : "Community_SaveDraft");
        title.TextChanged += (_, _) => { model.Title = title.Text; dialog.Validate(); };
        summary.TextChanged += (_, _) => model.Summary = summary.Text;
        publish.Click += (_, _) => { model.Publish = publish.IsChecked == true; Button(); };
        project.SelectionChanged += (_, _) => D1V.Controls.AsyncHandler.Run(async () =>
        {
            if (project.SelectedIndex < 0) return;
            var id = model.Projects[project.SelectedIndex].Id;
            var loading = model.SelectAsync(id);
            state.Text = CloudStrings.T("Community_Checking");
            dialog.Validate();
            await loading;
            if (model.ProjectId != id) return;
            title.Text = model.Title;
            summary.Text = model.Summary;
            publish.IsChecked = model.Publish;
            state.Text = model.Existing is { } post ? CloudStrings.T(post.IsPublished ? "Community_AlreadyShared" : "Community_HasDraft") : "";
            Button();
            dialog.Validate();
        });
        await D1V.Controls.UI.ShowDialogAsync(dialog);
        return saved;
    }
}

/// <summary>A component or skill: what it is and where to see it.</summary>
internal static class CommunityDetailDialogs
{
    public static async Task ShowAsync(FrameworkElement owner, CloudContext context, CommunityModel model, CommunityComponent component)
    {
        if (owner.XamlRoot is null) return;
        var p = Ui.Palette;
        var current = model.Current(component);
        var like = new Button { Content = CommunityCards.Likes(current.LikeCount, current.IsLiked) };
        var error = Ui.Text("", 12, p.Failure, wrap: true);
        like.Click += (_, _) => D1V.Controls.AsyncHandler.Run(async () =>
        {
            var (updated, failure) = await model.ToggleLikeAsync(current);
            current = updated;
            like.Content = CommunityCards.Likes(current.LikeCount, current.IsLiked);
            error.Text = failure ?? "";
        });
        var column = Ui.Column(10,
            CloudViews.Cover(component.PreviewImage, 420, 236),
            Ui.Text(component.Summary, 13, p.Text, wrap: true, selectable: true),
            component.Dependencies.Count == 0 ? null
                : Ui.Text(CloudStrings.TF("Community_Dependencies", string.Join(", ", component.Dependencies)), 12, p.SecondaryText, wrap: true, selectable: true),
            CloudViews.Actions(like, Ui.Button(CloudStrings.T("Community_CopyLink"), (_, _) => Ui.CopyText(component.PreviewUrl.AbsoluteUri), glyph: Glyph.Copy)),
            error);
        await Show(owner, component.Title, column, CloudStrings.T("Community_OpenPreview"), () => context.Shell.OpenWeb(component.PreviewUrl));
    }

    public static async Task ShowAsync(FrameworkElement owner, CloudContext context, CommunitySkill skill)
    {
        if (owner.XamlRoot is null) return;
        var p = Ui.Palette;
        var facts = string.Join("\n", new[]
        {
            skill.PublisherName.Length > 0 ? CloudStrings.TF("Community_By", skill.PublisherName) : null,
            skill.Category.Length > 0 ? CloudStrings.TF("Community_CategoryIs", skill.Category) : null,
            string.IsNullOrEmpty(skill.Version) ? null : CloudStrings.TF("Community_Version", skill.Version),
            string.IsNullOrEmpty(skill.RiskLevel) ? null : CloudStrings.TF("Community_Risk", skill.RiskLevel),
            skill.Tags.Count == 0 ? null : string.Join(", ", skill.Tags),
        }.Where(s => s is not null));
        var column = Ui.Column(10,
            Ui.Text(skill.Summary, 13, p.Text, wrap: true, selectable: true),
            Ui.Text(facts, 12, p.SecondaryText, wrap: true),
            Ui.Button(CloudStrings.T("Community_CopySkillId"), (_, _) => Ui.CopyText(skill.Slug), glyph: Glyph.Copy),
            Ui.Text(CloudStrings.T("Community_SkillUse"), 12, p.SecondaryText, wrap: true));
        await Show(owner, skill.Name, column, skill.SourceUrl is null ? null : CloudStrings.T("Community_ViewSource"),
            () => { if (skill.SourceUrl is { } url) context.Shell.OpenWeb(url); });
    }

    private static async Task Show(FrameworkElement owner, string title, FrameworkElement content, string? action, Action run)
    {
        content.MaxWidth = 420;
        var dialog = new ContentDialog
        {
            XamlRoot = owner.XamlRoot,
            RequestedTheme = owner.ActualTheme,
            Title = title,
            Content = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            PrimaryButtonText = action ?? "",
            CloseButtonText = CloudStrings.T("Community_Close"),
        };
        AutomationProperties.SetName(dialog, title);
        if (await D1V.Controls.UI.ShowDialogAsync(dialog) == ContentDialogResult.Primary) run();
    }
}
