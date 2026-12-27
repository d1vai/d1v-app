using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Cloud.Areas.Community;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace D1V.Workbench.Cloud.Areas.Account;

/// <summary>Personal API keys: list, create (the key is shown once) and delete.</summary>
public sealed partial class ApiKeysView : CloudDataView
{
    private readonly ApiKeysModel _model;
    private readonly ScrollViewer _scroller = Ui.PageScroller(new Grid());

    public ApiKeysView(CloudContext context, AccountPagesApi api) : base(context)
    {
        _model = new ApiKeysModel(api);
        Content = _scroller;
        Watch(_model.Keys);
    }

    public override void Refresh()
    {
        if (Context.Services.Online.IsOnline) Run(_model.LoadAsync);
    }

    protected override void Render() => CloudViews.SetPage(_scroller, Ui.Column(12,
        CloudViews.Actions(Ui.Button(CloudStrings.T("Account_CreateKey"), (_, _) => Run(CreateAsync), accent: true, glyph: Glyph.Add),
            Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh())),
        CloudViews.Remote(_model.Keys, List, Refresh)));

    private UIElement List(IReadOnlyList<ApiKey> keys)
    {
        if (keys.Count == 0) return Ui.EmptyState("\uE8D7", CloudStrings.T("Account_NoKeys"), CloudStrings.T("Account_NoKeysDetail"), P);
        var column = Ui.Column(8, Ui.Text(CloudStrings.T("Account_KeysWarning"), 12, P.SecondaryText, wrap: true));
        foreach (var key in keys)
        {
            var delete = Ui.Button(CloudStrings.T("Account_DeleteKey"), (_, _) => Run(() => DeleteAsync(key)));
            AutomationProperties.SetName(delete, CloudStrings.TF("Account_DeleteKeyTitle", key.Name));
            var details = string.Join(" · ", new[]
            {
                key.IsRevoked ? CloudStrings.T("Account_Revoked") : null,
                key.OriginAppName,
                AccountText.Day(key.CreatedAt) is { Length: > 0 } created ? CloudStrings.TF("Account_Created", created) : null,
                AccountText.Day(key.LastUsedAt) is { Length: > 0 } used ? CloudStrings.TF("Account_LastUsed", used) : CloudStrings.T("Account_NeverUsed"),
            }.Where(s => !string.IsNullOrEmpty(s)));
            column.Children.Add(Ui.Card(Ui.Columns("*,Auto", 12, Ui.Column(3,
                Ui.Text(key.Name, D1VTypography.RowTitle, P.Text, D1VTypography.SemiBold, maxLines: 1),
                Ui.Text(ApiKeysModel.Masked(key.KeyPrefix), 12, P.SecondaryText, mono: true),
                Ui.Text(details, 12, P.SecondaryText, wrap: true)), delete), P));
        }
        return column;
    }

    private async Task DeleteAsync(ApiKey key)
    {
        if (!await CloudViews.ConfirmAsync(this, CloudStrings.TF("Account_DeleteKeyTitle", key.Name), CloudStrings.T("Account_DeleteKeyDetail"),
                CloudStrings.T("Account_DeleteKey"))) return;
        await CloudViews.ReportAsync(this, await _model.DeleteAsync(key));
    }

    private async Task CreateAsync()
    {
        if (XamlRoot is null) return;
        var name = new TextBox { Header = CloudStrings.T("Account_KeyName"), PlaceholderText = CloudStrings.T("Account_KeyNameHint") };
        CreatedApiKey? created = null;
        var dialog = new CloudFormDialog(this, CloudStrings.T("Account_CreateKey"), CloudStrings.T("New_Create"), [name],
            () => name.Text.Trim().Length > 0, SubmitAsync);
        async Task<string?> SubmitAsync()
        {
            var (key, error) = await _model.CreateAsync(name.Text);
            created = key;
            return error;
        }
        name.TextChanged += (_, _) => dialog.Validate();
        await D1V.Controls.UI.ShowDialogAsync(dialog);
        if (created is not { } secret) return;
        await ShowOnceAsync(secret);
        await _model.LoadAsync();
    }

    /// <summary>The only time the key exists here: masked, and kept nowhere once this closes.</summary>
    private async Task ShowOnceAsync(CreatedApiKey key)
    {
        if (XamlRoot is null) return;
        var value = Ui.Text(ApiKeysModel.MaskedSecret(key.Secret), 13, P.Text, wrap: true, mono: true);
        var reveal = new CheckBox { Content = CloudStrings.T("Account_Reveal") };
        var copy = new Button { Content = CloudStrings.T("Account_CopyKey") };
        var column = Ui.Column(10, value, reveal, copy, Ui.Text(CloudStrings.T("Account_KeyOnce"), 12, P.SecondaryText, wrap: true));
        column.MinWidth = 360;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = CloudStrings.TF("Account_KeyCreated", key.Name),
            Content = column,
            CloseButtonText = CloudStrings.T("Account_Done"),
        };
        var taken = false;
        reveal.Click += (_, _) =>
        {
            var shown = reveal.IsChecked == true;
            value.Text = shown ? key.Secret : ApiKeysModel.MaskedSecret(key.Secret);
            value.IsTextSelectionEnabled = shown;
            taken |= shown;
        };
        copy.Click += (_, _) =>
        {
            // Kept out of the clipboard history and of other devices.
            var package = new DataPackage();
            package.SetText(key.Secret);
            if (!Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false })) return;
            taken = true;
            copy.Content = CloudStrings.T("Account_Copied");
        };
        // Escape must not lose a key nobody has taken yet; the button says it deliberately.
        var done = false;
        dialog.CloseButtonClick += (_, _) => done = true;
        dialog.Closing += (_, args) => args.Cancel = !done && !taken;
        await D1V.Controls.UI.ShowDialogAsync(dialog);
        value.Text = "";
    }
}
