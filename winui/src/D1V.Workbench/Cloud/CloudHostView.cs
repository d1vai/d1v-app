using System.ComponentModel;
using D1V.Core.Account;
using D1V.Workbench.Common;
using D1V.Workbench.Onboarding;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace D1V.Workbench.Cloud;

/// <summary>
/// The frame of the cloud pages in a window: the back stack, the signed-out and offline states,
/// and the page on top. Alt+Left and the mouse's back button go back.
/// </summary>
public sealed partial class CloudHostView : UserControl
{
    private readonly WorkbenchServices _services;
    private readonly CloudServices? _cloud;
    private readonly CloudShell _shell;
    private readonly CloudNavigator _navigator;
    private readonly Dictionary<CloudEntry, UIElement> _pages = [];
    private readonly Button _back;
    private readonly InfoBar _offline;
    private readonly ContentControl _body;
    private (CloudScreen Screen, CloudEntry Entry, bool Online)? _shown;
    private bool _online;

    public CloudHostView(WorkbenchServices services, CloudRoute root, CloudShell shell)
    {
        _services = services;
        _cloud = CloudServices.For(services);
        _shell = shell;
        _navigator = new CloudNavigator(root);
        _online = services.Online.IsOnline;
        IsTabStop = false;

        var label = Ui.Row(6, new FontIcon { Glyph = "\uE72B", FontSize = 12 }, new TextBlock { Text = CloudStrings.T("Cloud_Back") });
        _back = new Button { Content = label, Margin = new Thickness(16, 8, 16, 0), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(_back, CloudStrings.T("Cloud_Back"));
        ToolTipService.SetToolTip(_back, CloudStrings.T("Cloud_BackTip"));
        _back.Click += (_, _) => _navigator.Back();
        _offline = CloudUi.Notice(CloudStrings.T("Cloud_OfflineStale"), InfoBarSeverity.Warning);
        _offline.Margin = new Thickness(16, 8, 16, 0);
        _body = new ContentControl
        {
            IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        Content = Ui.Rows("Auto,Auto,*", _back, _offline, _body);

        var accelerator = new KeyboardAccelerator { Key = VirtualKey.Left, Modifiers = VirtualKeyModifiers.Menu };
        accelerator.Invoked += (_, args) => args.Handled = _navigator.Back();
        KeyboardAccelerators.Add(accelerator);
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsXButton1Pressed) e.Handled = _navigator.Back();
        };

        _navigator.Changed += Update;
        Loaded += (_, _) =>
        {
            Unsubscribe();
            _services.Online.Changed += OnOnline;
            if (_services.Account is { } account) account.PropertyChanged += OnAccount;
            _online = _services.Online.IsOnline;
            Update();
        };
        Unloaded += (_, _) => Unsubscribe();
        ActualThemeChanged += (_, _) => { _pages.Clear(); _shown = null; Update(); };
        Update();
    }

    private void Unsubscribe()
    {
        _services.Online.Changed -= OnOnline;
        if (_services.Account is { } account) account.PropertyChanged -= OnAccount;
    }

    private void OnOnline(bool online)
    {
        var back = online && !_online;
        _online = online;
        Update();
        if (back && _pages.GetValueOrDefault(_navigator.Current) is ICloudPage page) page.Refresh();
    }

    private void OnAccount(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AccountStore.Phase)) return;
        // Another account must not find this one's pages.
        if (_services.Account?.IsSignedIn != true)
        {
            _pages.Clear();
            _shown = null;
            _navigator.PopToRoot();
        }
        Update();
    }

    private void Update()
    {
        var entry = _navigator.Current;
        foreach (var gone in _pages.Keys.Where(k => !_navigator.Stack.Contains(k)).ToList()) _pages.Remove(gone);
        _back.Visibility = _navigator.CanGoBack ? Visibility.Visible : Visibility.Collapsed;

        var hasData = _pages.ContainsKey(entry) || entry.Route switch
        {
            ProjectsRoute => _cloud?.Projects.HasData == true,
            ProjectRoute r => _cloud?.Projects.Find(r.ProjectId) is not null,
            _ => false,
        };
        var screen = CloudGate.Evaluate(_services.Account?.Phase ?? AccountPhase.SignedOut, _online, hasData);
        _offline.Visibility = screen == CloudScreen.Content && !_online ? Visibility.Visible : Visibility.Collapsed;
        // The same page stays in place (a tab switch is the page's own business).
        var key = (screen, entry, screen != CloudScreen.Content && _online);
        if (_shown == key) return;
        _shown = key;
        AutomationProperties.SetName(this, entry.Route is CommunityRoute or CommunityPostRoute or PublicUserRoute
            ? CloudPages.Title(CloudPage.Community) : CloudPages.Title(CloudPage.Projects));
        _body.Content = screen switch
        {
            CloudScreen.Restoring => Ui.EmptyState("", CloudStrings.T("Cloud_Loading"), null, Ui.Palette, spinner: true),
            CloudScreen.SignedOut => SignedOut(),
            CloudScreen.Offline => Ui.EmptyState("\uEB55", CloudStrings.T("Cloud_OfflineTitle"), CloudStrings.T("Cloud_OfflineDetail"), Ui.Palette),
            _ => Page(entry),
        };
    }

    private UIElement SignedOut()
    {
        var state = Ui.EmptyState("\uE77B", CloudStrings.T("Cloud_SignedOutTitle"), CloudStrings.T("Cloud_SignedOutDetail"), Ui.Palette,
            CloudStrings.T("Cloud_SignIn"), (_, _) => _shell.ShowSignIn());
        if (state is Panel panel && panel.Children.LastOrDefault() is Button button) button.IsEnabled = _online;
        return state;
    }

    private UIElement Page(CloudEntry entry)
    {
        if (_pages.TryGetValue(entry, out var page)) return page;
        // Signed in, so the account and its models exist.
        var context = new CloudContext(_services, _cloud!, _navigator, _shell);
        page = entry.Route switch
        {
            ProjectRoute => new ProjectDetailView(context, entry),
            { } route when CloudAreas.Find(route) is { } area => area.Create(route, context),
            var route => Handoff(route, CloudPages.Title(CloudPage.Projects), _shell, _online),
        };
        // A hand-off page depends on the connection: made again each time.
        if (entry.Route is ProjectRoute || CloudAreas.Find(entry.Route) is not null) _pages[entry] = page;
        return page;
    }

    /// <summary>A page the app does not show itself: a button that opens it on d1v.ai.</summary>
    internal static FrameworkElement Handoff(CloudRoute route, string title, CloudShell shell, bool online)
    {
        var state = Ui.EmptyState("\uE774", title, CloudStrings.T(online ? "Cloud_WebDetail" : "Cloud_OfflineDetail"), Ui.Palette,
            CloudStrings.T("Cloud_OpenOnWeb"), (_, _) => shell.OpenWeb(route.WebUrl));
        if (state is Panel panel && panel.Children.LastOrDefault() is Button button) button.IsEnabled = online;
        return state;
    }
}
