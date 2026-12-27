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
/// Settings → Cloud Computer (CloudComputerSettingsView.swift): the switch with the state, keeping
/// the PC awake, waiting requests and what each device may do. The shell asks for it with the page
/// key "cloud".
/// </summary>
public sealed partial class CloudComputerPage : UserControl
{
    private readonly WorkbenchServices _services;
    private readonly LocalRemoteControl _remote;
    private readonly StackPanel _body = Ui.Column(SettingsKit.GroupSpacing);

    public CloudComputerPage(WorkbenchServices services)
    {
        _services = services;
        _remote = services.Store.Remote;
        _body.Padding = SettingsKit.PagePadding;
        Content = Ui.SettingsScroller(_body, SettingsKit.PageMaxWidth);
        Action changed = () => DispatcherQueue?.TryEnqueue(Update);
        Loaded += (_, _) =>
        {
            _remote.Changed += changed;
            Update();
            _ = _remote.RefreshAsync();
        };
        Unloaded += (_, _) => _remote.Changed -= changed;
        Update();
    }

    private void Update()
    {
        var p = Ui.PaletteOf(this);
        _body.Children.Clear();
        var title = SettingsKit.Title(ViewStrings.T("Cloud_Title"));
        title.Margin = new Thickness(0, 0, 0, SettingsKit.TitleSpacing - SettingsKit.GroupSpacing);
        _body.Children.Add(title);
        if (!_remote.IsSupported)
        {
            _body.Children.Add(SettingsKit.Card("\uE946", ViewStrings.T("Cloud_Title"), ViewStrings.T("Cloud_Unsupported"), null));
            return;
        }
        if (_remote.IsPaused) _body.Children.Add(PausedCard(p));
        _body.Children.Add(Switches(p));
        if (_remote.Requests.Count > 0) _body.Children.Add(Section(p, "Cloud_Waiting", _remote.Requests.Select(RequestCard)));
        _body.Children.Add(Devices(p));
        if (_remote.IsOn && _remote.Status?.SignedIn is { Count: > 0 } others)
            _body.Children.Add(Section(p, "Cloud_SignedIn", others.Select(d =>
                SettingsKit.Card(CloudComputerText.Glyph(d.Platform, d.Model), d.Name, ViewStrings.T("Cloud_ChooseThisPC"), null))));
    }

    private static StackPanel Section(D1VPalette p, string key, IEnumerable<FrameworkElement> cards)
    {
        var rows = Ui.Column(SettingsKit.CardSpacing);
        foreach (var card in cards) rows.Children.Add(card);
        return Ui.Column(6, Ui.SectionTitle(ViewStrings.T(key), p), rows);
    }

    private StackPanel Switches(D1VPalette p)
    {
        var on = Switch(ViewStrings.T("Cloud_Title"), _remote.IsOn, _remote.CanSwitch, value => _ = _remote.SetEnabledAsync(value));
        var rows = Ui.Column(SettingsKit.CardSpacing,
            SettingsKit.Card("\uE753", ViewStrings.T("Cloud_Title"), CloudComputerText.Line(_remote), on));
        if (_remote.IsOn)
        {
            var awake = Switch(ViewStrings.T("Cloud_KeepAwake"), _remote.Status?.KeepAwake ?? true, _remote.Status is not null,
                value => _ = _remote.SetKeepAwakeAsync(value));
            rows.Children.Add(SettingsKit.Card("\uE706", ViewStrings.T("Cloud_KeepAwake"), ViewStrings.T("Cloud_KeepAwakeDetail"), awake));
        }
        var note = _remote.Error ?? _remote.State switch
        {
            CloudComputerState.Offline => ViewStrings.T("Cloud_OfflineDetail"),
            CloudComputerState.Rejected => ViewStrings.T("Cloud_RejectedDetail"),
            _ => null,
        };
        if (note is not null) rows.Children.Add(Ui.Text(note, D1VTypography.Caption, _remote.Error is null ? p.SecondaryText : p.Failure, wrap: true));
        return rows;
    }

    private static ToggleSwitch Switch(string name, bool isOn, bool enabled, Action<bool> set)
    {
        var toggle = new ToggleSwitch { IsOn = isOn, IsEnabled = enabled, MinWidth = 0, OnContent = "", OffContent = "" };
        AutomationProperties.SetName(toggle, name);
        toggle.Toggled += (_, _) => set(toggle.IsOn);
        return toggle;
    }

    private FrameworkElement PausedCard(D1VPalette p)
    {
        var upgrade = Ui.Button(ViewStrings.T("Cloud_Upgrade"), (_, _) => Open(AccountSettingsModel.PricingUrl), glyph: "\uE8A7");
        var use = Ui.Button(ViewStrings.T("Cloud_UseThisPC"), (_, _) => _ = _remote.UseThisComputerAsync());
        use.IsEnabled = !_remote.IsSwitchingComputer;
        return SettingsKit.Card("\uE769", ViewStrings.T("Cloud_PausedTitle"),
            CloudComputerText.Paused(_remote.Status?.Plan, _remote.Status?.MaxComputers), null, footer: new WrapRow(upgrade, use));
    }

    private FrameworkElement RequestCard(LocalRemoteRequest request)
    {
        // Asked about here: the main window may be behind this one.
        var review = Ui.Button(ViewStrings.T("Cloud_Review"), (_, _) => AsyncHandler.Run(async () =>
        {
            _remote.Show(request.RequestId);
            if (XamlRoot is { } root) await CloudComputerRequestDialog.PresentAsync(_remote, root, ActualTheme);
        }), accent: true);
        return SettingsKit.Card(CloudComputerText.Glyph(request.Platform, request.Model), request.Name,
            ViewStrings.TF("Cloud_CodeLine", CloudComputerText.Code(request.Code)), review);
    }

    private StackPanel Devices(D1VPalette p)
    {
        var rows = Ui.Column(SettingsKit.CardSpacing);
        var devices = _remote.Status?.Devices ?? [];
        if (devices.Count == 0)
        {
            var empty = !_remote.IsSignedIn ? ViewStrings.T("Cloud_EmptySignedOut")
                : !_remote.IsOn ? ViewStrings.T("Cloud_EmptyOff")
                : ViewStrings.TF("Cloud_EmptyOn", _remote.Status?.AccountLabel ?? "D1V");
            rows.Children.Add(Ui.Text(empty, D1VTypography.Caption, p.SecondaryText, wrap: true));
        }
        foreach (var device in devices)
        {
            var seen = CloudComputerText.Seen(device, DateTimeOffset.Now);
            var detail = device.Model.Length == 0 || device.Model == device.Name ? seen : $"{device.Model} · {seen}";
            rows.Children.Add(SettingsKit.Card(CloudComputerText.Glyph(device.Platform, device.Model), device.Name, detail, AccessMenu(device)));
        }
        rows.Children.Add(Ui.Text(ViewStrings.T("Cloud_Privacy"), D1VTypography.Caption, p.SecondaryText, wrap: true));
        return Ui.Column(6, Ui.SectionTitle(ViewStrings.T("Cloud_Devices"), p), rows);
    }

    private DropDownButton AccessMenu(LocalRemoteDevice device)
    {
        var menu = new MenuFlyout();
        foreach (var level in CloudComputerText.Levels)
        {
            var item = new RadioMenuFlyoutItem { Text = CloudComputerText.Title(level), GroupName = device.DeviceId, IsChecked = device.Access == level };
            ToolTipService.SetToolTip(item, CloudComputerText.Explanation(level));
            AutomationProperties.SetHelpText(item, CloudComputerText.Explanation(level));
            item.Click += (_, _) => AsyncHandler.Run(async () =>
            {
                if (level == device.Access) return;
                if (level == LocalRemoteAccess.Full && !await ConfirmAsync(ViewStrings.TF("Cloud_FullAsk", device.Name),
                        ViewStrings.T("Cloud_FullWarning"), ViewStrings.T("Cloud_GiveFull")))
                {
                    Update();
                    return;
                }
                await _remote.SetAccessAsync(device.DeviceId, level);
            });
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var remove = new MenuFlyoutItem { Text = ViewStrings.T("Cloud_Remove") };
        remove.Click += (_, _) => AsyncHandler.Run(async () =>
        {
            if (await ConfirmAsync(ViewStrings.TF("Cloud_RemoveAsk", device.Name), ViewStrings.T("Cloud_RemoveDetail"), ViewStrings.T("Cloud_RemoveDo")))
                await _remote.RemoveAsync(device.DeviceId);
        });
        menu.Items.Add(remove);
        var button = new DropDownButton { Content = CloudComputerText.Title(device.Access), Flyout = menu };
        AutomationProperties.SetName(button, ViewStrings.TF("Cloud_AccessFor", device.Name));
        return button;
    }

    private async Task<bool> ConfirmAsync(string title, string detail, string action)
    {
        if (XamlRoot is null) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = title, Content = detail, PrimaryButtonText = action,
            CloseButtonText = ViewStrings.T("Cloud_Cancel"), DefaultButton = ContentDialogButton.Close, RequestedTheme = ActualTheme,
        };
        return await D1V.Controls.UI.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private void Open(Uri url)
    {
        try { _services.Launcher.Open(url.AbsoluteUri); } catch (Exception) { }
    }
}
