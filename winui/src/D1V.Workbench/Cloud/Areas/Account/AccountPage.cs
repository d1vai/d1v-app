using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Account;

/// <summary>Profile, API keys, connected accounts and invites, one tab each.</summary>
public sealed partial class AccountPage : UserControl, ICloudPage
{
    private enum Tab { Profile, ApiKeys, Connections, Invites }

    private readonly CloudContext _context;
    private readonly AccountPagesApi _api;
    private readonly Dictionary<Tab, UIElement> _views = [];
    private readonly SelectorBar _bar = new();
    private readonly ContentControl _body = new()
    {
        IsTabStop = false,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch,
    };

    public AccountPage(CloudContext context, AccountPagesApi api)
    {
        _context = context;
        _api = api;
        IsTabStop = false;
        var p = Ui.Palette;
        foreach (var tab in Enum.GetValues<Tab>())
            _bar.Items.Add(new SelectorBarItem { Text = CloudStrings.T("Account_Tab_" + tab), Tag = tab });
        AutomationProperties.SetName(_bar, CloudStrings.T("Account_Title"));
        _bar.SelectionChanged += (_, _) => Show();
        _bar.SelectedItem = _bar.Items[0];
        var plan = Ui.Button(CloudStrings.T("Account_PlanTitle"), (_, _) => _context.Navigator.Push(new PlanRoute()));
        var header = Ui.Column(10, Ui.Columns("*,Auto", 8, CloudUi.Heading(CloudStrings.T("Account_Title"), p), plan), _bar);
        header.Margin = new Thickness(24, 16, 24, 0);
        header.MaxWidth = CloudUi.ContentWidth;
        Content = Ui.Rows("Auto,*", header, _body);
        Show();
    }

    public void Refresh() => (_body.Content as ICloudPage)?.Refresh();

    private void Show()
    {
        if (_bar.SelectedItem?.Tag is not Tab tab) return;
        if (!_views.TryGetValue(tab, out var view))
        {
            view = tab switch
            {
                Tab.ApiKeys => new ApiKeysView(_context, _api),
                Tab.Connections => new GitHubView(_context, _api),
                Tab.Invites => new InvitesView(_context, _api),
                _ => new ProfileView(_context, _api),
            };
            _views[tab] = view;
        }
        _body.Content = view;
    }
}
