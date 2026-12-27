using D1V.Core.Cloud;
using D1V.Workbench.Cloud.Areas.Community;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Account;

/// <summary>Company details, sign-in email and password, account deletion (ProfileView.swift).</summary>
public sealed partial class ProfileView : CloudDataView
{
    private readonly ProfileModel _model;
    private readonly ScrollViewer _scroller = Ui.PageScroller(new Grid());
    private readonly TextBox _company = new() { Header = CloudStrings.T("Account_Company") };
    private readonly TextBox _website = new() { Header = CloudStrings.T("Account_Website") };
    private readonly TextBox _industry = new() { Header = CloudStrings.T("Account_Industry") };
    private readonly Button _save;
    private UserProfile? _filled;
    private StackPanel? _fields;

    public ProfileView(CloudContext context, AccountPagesApi api) : base(context)
    {
        _model = new ProfileModel(api, context.Account);
        _save = Ui.Button(CloudStrings.T("Account_Save"), (_, _) => Run(SaveAsync), accent: true);
        foreach (var box in new[] { _company, _website, _industry }) box.TextChanged += (_, _) => UpdateSave();
        Content = _scroller;
        Watch(_model.Profile);
    }

    public override void Refresh()
    {
        // Typing is not thrown away by a reload.
        if (Context.Services.Online.IsOnline && !Dirty) Run(_model.LoadAsync);
    }

    private bool Dirty => _model.Changes(_company.Text, _website.Text, _industry.Text).Count > 0;

    private void UpdateSave() => _save.IsEnabled = Dirty;

    private async Task SaveAsync()
    {
        _save.IsEnabled = false;
        var error = await _model.SaveAsync(_company.Text, _website.Text, _industry.Text);
        UpdateSave();
        await CloudViews.ReportAsync(this, error);
    }

    protected override void Render()
    {
        // The fields live across redraws: emptied out of the last panel first. (FrameworkElement.Parent
        // is not reliable for a panel that has not been loaded, and a second parent is a XAML crash.)
        _fields?.Children.Clear();
        if (_model.Profile.Value is { } profile && profile != _filled)
        {
            _filled = profile;
            _company.Text = profile.CompanyName;
            _website.Text = profile.CompanyWebsite;
            _industry.Text = profile.Industry;
        }
        UpdateSave();
        CloudViews.SetPage(_scroller, Ui.Column(0, CloudViews.Remote(_model.Profile, Page, Refresh)));
    }

    private UIElement Page(UserProfile profile)
    {
        var user = Context.Account.User;
        var name = user?.DisplayName ?? "";
        return Ui.Column(16,
            Ui.Row(12, CloudViews.Person(profile.Picture.Length > 0 ? profile.Picture : user?.Picture, name, 64), Ui.Column(3,
                Ui.Text(name, D1V.Controls.Theme.D1VTypography.RowTitle, P.Text),
                Ui.Text(user?.Email ?? "—", 13, P.SecondaryText, selectable: true),
                PhotoLink())),
            CloudUi.Section(CloudStrings.T("Account_SignInSection"), P,
                CloudViews.Actions(
                    Ui.Button(CloudStrings.T(_model.HasEmail ? "Account_ChangeEmail" : "Account_AddEmail"), (_, _) => Run(EmailAsync)),
                    new Button { Content = CloudStrings.T("Account_SetPassword"), IsEnabled = _model.HasEmail }.OnClick(() => Run(PasswordAsync))),
                Ui.Text(CloudStrings.T(_model.HasEmail ? "Account_PasswordDetail" : "Account_PasswordNeedsEmail"), 12, P.SecondaryText, wrap: true)),
            CloudUi.Section(CloudStrings.T("Account_CompanySection"), P, _fields = Ui.Column(8, _company, _website, _industry, _save)),
            CloudUi.Section(CloudStrings.T("Account_Delete"), P,
                Ui.Text(CloudStrings.T("Account_DeleteSummary"), 12, P.SecondaryText, wrap: true),
                Ui.Button(CloudStrings.T("Account_DeleteAsk"), (_, _) => Run(DeleteAsync))));
    }

    private HyperlinkButton PhotoLink()
    {
        var link = new HyperlinkButton { Content = CloudStrings.T("Account_PhotoOnWeb"), Padding = new Thickness(0) };
        link.Click += (_, _) => Context.Shell.OpenWeb(D1V.Workbench.Settings.AccountSettingsModel.ManageUrl);
        return link;
    }

    private async Task EmailAsync()
    {
        if (XamlRoot is null) return;
        var email = new TextBox { Header = CloudStrings.T("Account_NewEmail") };
        var send = new Button { Content = CloudStrings.T("Account_SendCode"), IsEnabled = false };
        var code = new TextBox { Header = CloudStrings.T("Account_Code"), IsEnabled = false };
        var note = Ui.Text("", 12, P.SecondaryText, wrap: true);
        string? sentTo = null;
        CloudFormDialog? dialog = null;
        dialog = new CloudFormDialog(this, CloudStrings.T(_model.HasEmail ? "Account_ChangeEmail" : "Account_AddEmail"), CloudStrings.T("Account_Confirm"),
            [email, send, note, code], () => sentTo is not null && code.Text.Trim().Length >= 4, () => _model.ConfirmEmailAsync(sentTo!, code.Text));
        email.TextChanged += (_, _) =>
        {
            send.IsEnabled = ProfileModel.IsEmail(email.Text);
            // A code belongs to the address it was sent to.
            if (sentTo is not null && email.Text.Trim() != sentTo) { sentTo = null; code.IsEnabled = false; note.Text = ""; dialog.Validate(); }
        };
        code.TextChanged += (_, _) => dialog.Validate();
        send.Click += (_, _) => Run(SendAsync);
        async Task SendAsync()
        {
            var address = email.Text.Trim();
            send.IsEnabled = false;
            var error = await _model.SendEmailCodeAsync(address);
            send.IsEnabled = true;
            if (error is not null) { if (error.Length > 0) dialog.Show(error); return; }
            sentTo = address;
            code.IsEnabled = true;
            note.Text = CloudStrings.TF("Account_CodeSent", address);
            dialog.Validate();
        }
        await D1V.Controls.UI.ShowDialogAsync(dialog);
    }

    private async Task PasswordAsync()
    {
        if (XamlRoot is null) return;
        var password = new PasswordBox { Header = CloudStrings.T("Account_NewPassword") };
        var confirm = new PasswordBox { Header = CloudStrings.T("Account_ConfirmPassword") };
        var note = Ui.Text(CloudStrings.TF("Account_PasswordLength", ProfileModel.MinimumPasswordLength), 12, P.SecondaryText, wrap: true);
        var dialog = new CloudFormDialog(this, CloudStrings.T("Account_SetPassword"), CloudStrings.T("Account_Save"), [password, confirm, note],
            () => ProfileModel.IsValidPassword(password.Password, confirm.Password), () => _model.SetPasswordAsync(password.Password));
        void Changed()
        {
            note.Text = confirm.Password.Length > 0 && confirm.Password != password.Password
                ? CloudStrings.T("Account_PasswordMismatch")
                : CloudStrings.TF("Account_PasswordLength", ProfileModel.MinimumPasswordLength);
            dialog.Validate();
        }
        password.PasswordChanged += (_, _) => Changed();
        confirm.PasswordChanged += (_, _) => Changed();
        await D1V.Controls.UI.ShowDialogAsync(dialog);
        password.Password = confirm.Password = "";
    }

    /// <summary>A code by email, the typed word, then one more question.</summary>
    private async Task DeleteAsync()
    {
        if (XamlRoot is null) return;
        var warning = Ui.Text(CloudStrings.T("Account_DeleteWarning"), 13, P.Failure, wrap: true);
        var plan = Context.Account.Plan != D1V.Core.Account.AccountPlan.Free && Context.Account.Membership?.Source == "subscription"
            ? Ui.Text(CloudStrings.T("Account_DeleteSubscription"), 13, P.Waiting, wrap: true)
            : null;
        if (!_model.HasEmail)
        {
            await CloudViews.ReportAsync(this, CloudStrings.T("Account_DeleteNeedsEmail"));
            return;
        }
        var send = new Button { Content = CloudStrings.T("Account_EmailCode") };
        var note = Ui.Text("", 12, P.SecondaryText, wrap: true);
        var code = new TextBox { Header = CloudStrings.T("Account_Code"), IsEnabled = false };
        var word = new TextBox { Header = CloudStrings.TF("Account_TypeToConfirm", ProfileModel.DeleteWord), IsEnabled = false };
        var sent = false;
        var proceed = false;
        var fields = new UIElement?[] { warning, plan, send, note, code, word }.OfType<UIElement>();
        var dialog = new CloudFormDialog(this, CloudStrings.T("Account_Delete"), CloudStrings.T("Account_DeletePermanently"), fields,
            () => sent && ProfileModel.CanDelete(code.Text, word.Text), () => { proceed = true; return Task.FromResult<string?>(null); })
        {
            DefaultButton = ContentDialogButton.Close,
        };
        code.TextChanged += (_, _) => dialog.Validate();
        word.TextChanged += (_, _) => dialog.Validate();
        send.Click += (_, _) => Run(SendAsync);
        async Task SendAsync()
        {
            send.IsEnabled = false;
            var error = await _model.SendDeleteCodeAsync();
            send.IsEnabled = true;
            if (error is not null) { if (error.Length > 0) dialog.Show(error); return; }
            sent = true;
            code.IsEnabled = word.IsEnabled = true;
            note.Text = CloudStrings.TF("Account_CodeSent", Context.Account.User?.Email);
            dialog.Validate();
        }
        await D1V.Controls.UI.ShowDialogAsync(dialog);
        if (!proceed) return;
        if (!await CloudViews.ConfirmAsync(this, CloudStrings.T("Account_DeleteFinalTitle"), CloudStrings.T("Account_DeleteFinal"),
                CloudStrings.T("Account_DeletePermanently"))) return;
        await CloudViews.ReportAsync(this, await _model.DeleteAccountAsync(code.Text, word.Text));
    }
}

internal static class ButtonExtensions
{
    public static Button OnClick(this Button button, Action action)
    {
        button.Click += (_, _) => action();
        return button;
    }
}
