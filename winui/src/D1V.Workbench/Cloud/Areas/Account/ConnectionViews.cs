using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Cloud.Areas.Community;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Account;

/// <summary>The GitHub connection: status, connect in the browser, disconnect.</summary>
public sealed partial class GitHubView : CloudDataView
{
    private readonly GitHubModel _model;
    private readonly ScrollViewer _scroller = Ui.PageScroller(new Grid());
    private bool _waiting;

    public GitHubView(CloudContext context, AccountPagesApi api) : base(context)
    {
        _model = new GitHubModel(api);
        Content = _scroller;
        Watch(_model.Connection);
    }

    public override void Refresh()
    {
        if (Context.Services.Online.IsOnline) Run(_model.LoadAsync);
    }

    protected override void Render() => CloudViews.SetPage(_scroller, Ui.Column(12,
        CloudViews.Remote(_model.Connection, Card, Refresh)));

    private UIElement Card(GitHubConnection c)
    {
        var status = !c.Connected ? "Account_GitHub_NotConnected" : c.NeedsReconnect ? "Account_GitHub_Reconnect" : "Account_GitHub_Connected";
        var header = Ui.Row(12, CloudViews.Person(c.AvatarUrl, c.Login ?? CloudStrings.T("Account_GitHub_Name"), 44), Ui.Column(3,
            Ui.Text(CloudStrings.T("Account_GitHub_Name"), D1VTypography.RowTitle, P.Text, D1VTypography.SemiBold),
            c.Connected && !string.IsNullOrEmpty(c.Login) ? Ui.Text("@" + c.Login, 13, P.SecondaryText) : null,
            Ui.Text(CloudStrings.T(status), 13, c.Connected && !c.NeedsReconnect ? P.Success : P.SecondaryText)));
        var actions = !c.Configured ? null : CloudViews.Actions(
            c.Connected && !c.NeedsReconnect ? null
                : Ui.Button(CloudStrings.T(c.Connected ? "Account_GitHub_ReconnectAction" : "Account_GitHub_Connect"), (_, _) => Run(ConnectAsync), accent: true),
            c.Connected ? Ui.Button(CloudStrings.T("Account_GitHub_Disconnect"), (_, _) => Run(DisconnectAsync)) : null,
            Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh()));
        return Ui.Column(12, Ui.Card(header, P),
            Ui.Text(CloudStrings.T(c.Configured ? "Account_GitHub_Detail" : "Account_GitHub_Unavailable"), 12, P.SecondaryText, wrap: true),
            actions,
            _waiting ? Ui.Text(CloudStrings.T("Account_GitHub_Finish"), 12, P.SecondaryText, wrap: true) : null);
    }

    private async Task ConnectAsync()
    {
        var (url, error) = await _model.ConnectAsync();
        if (url is null) { await CloudViews.ReportAsync(this, error); return; }
        Context.Shell.OpenWeb(url);
        _waiting = true;
        Render();
    }

    private async Task DisconnectAsync()
    {
        if (!await CloudViews.ConfirmAsync(this, CloudStrings.T("Account_GitHub_DisconnectTitle"), CloudStrings.T("Account_GitHub_DisconnectDetail"),
                CloudStrings.T("Account_GitHub_Disconnect"))) return;
        _waiting = false;
        await CloudViews.ReportAsync(this, await _model.DisconnectAsync());
    }
}

/// <summary>The invite code, its link and who joined with it.</summary>
public sealed partial class InvitesView : CloudDataView
{
    private readonly InvitesModel _model;
    private readonly ScrollViewer _scroller = Ui.PageScroller(new Grid());

    public InvitesView(CloudContext context, AccountPagesApi api) : base(context)
    {
        _model = new InvitesModel(api);
        Content = _scroller;
        Watch(_model.Profile);
        Watch(_model.People);
    }

    public override void Refresh()
    {
        if (Context.Services.Online.IsOnline) Run(_model.LoadAsync);
    }

    protected override void Render()
    {
        var code = _model.Code;
        CloudViews.SetPage(_scroller, Ui.Column(16,
            code.Length == 0 ? null : CloudUi.Section(CloudStrings.T("Account_InviteCode"), P,
                Ui.Text(code, 18, P.Text, D1VTypography.SemiBold, mono: true, selectable: true),
                CloudViews.Actions(
                    Ui.Button(CloudStrings.T("Account_CopyCode"), (_, _) => Ui.CopyText(code), glyph: Glyph.Copy),
                    Ui.Button(CloudStrings.T("Account_CopyInvite"), (_, _) => Ui.CopyText(InvitesModel.InviteLink(code).AbsoluteUri), glyph: Glyph.Copy)),
                Ui.Text(CloudStrings.T("Account_InviteDetail"), 12, P.SecondaryText, wrap: true)),
            CloudViews.Remote(_model.People, people =>
            {
                if (people.Count == 0) return Ui.EmptyState("\uE8FA", CloudStrings.T("Account_NoInvites"), CloudStrings.T("Account_NoInvitesDetail"), P);
                var list = Ui.Column(8, Ui.SectionTitle(CloudStrings.TF("Account_Joined", people.Count), P));
                foreach (var person in people)
                    list.Children.Add(Ui.Row(10, CloudViews.Person(person.Picture, person.DisplayName), Ui.Column(1,
                        Ui.Text(person.DisplayName, 13, P.Text),
                        person.Email is { Length: > 0 } email && email != person.DisplayName ? Ui.Text(email, 12, P.SecondaryText) : null)));
                return list;
            }, Refresh)));
    }
}
