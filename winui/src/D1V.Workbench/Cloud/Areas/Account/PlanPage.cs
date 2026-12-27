using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Cloud.Areas.Community;
using D1V.Workbench.Common;
using D1V.Workbench.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Account;

/// <summary>
/// Plan, limits, wallet and history (PlanUsageView.swift). Read only: choosing, buying, topping up
/// and cancelling open d1v.ai in the browser.
/// </summary>
public sealed partial class PlanPage : CloudDataView
{
    private readonly PlanModel _model;
    private readonly ScrollViewer _scroller = Ui.PageScroller(new Grid());
    private readonly HashSet<string> _open = [];

    public PlanPage(CloudContext context, AccountPagesApi api) : base(context)
    {
        _model = new PlanModel(api, context.Account);
        Content = _scroller;
        Watch(_model.Plan);
        Watch(_model.Balances);
        Watch(_model.Credits);
        Watch(_model.Orders);
        Watch(_model.Usage);
        Watch(_model.Packages);
    }

    public override void Refresh()
    {
        if (Context.Services.Online.IsOnline) Run(_model.LoadAsync);
    }

    protected override void Render() => CloudViews.SetPage(_scroller, Ui.Column(16,
        Ui.Columns("*,Auto,Auto", 8, CloudUi.Heading(CloudStrings.T("Account_PlanTitle"), P),
            Ui.IconButton("\uE72C", CloudStrings.T("Cloud_Refresh"), P, (_, _) => Refresh()),
            Ui.Button(CloudStrings.T("Account_Title"), (_, _) => Context.Navigator.Push(new AccountRoute()), glyph: "\uE77B")),
        CloudViews.Remote(_model.Plan, Current, Refresh),
        CloudUi.Section(CloudStrings.T("Account_Wallet"), P, CloudViews.Remote(_model.Balances, Wallet, Refresh)),
        CloudUi.Section(CloudStrings.T("Account_Plans"), P, CloudViews.Remote(_model.Packages, Plans, Refresh)),
        History("usage", "Account_Usage", () => Usage()),
        History("credits", "Account_Credits", () => CloudViews.Remote(_model.Credits, Credits, Refresh)),
        History("orders", "Account_Orders", () => CloudViews.Remote(_model.Orders, Orders, Refresh))));

    private UIElement Current(PlanDetails plan)
    {
        var m = plan.Membership;
        var hours = m.WorkspaceHoursLimit is { } limit
            ? CloudStrings.TF("Account_Hours", Math.Min(m.WorkspaceHoursUsed, limit).ToString("0.#"), limit.ToString("0.#"))
            : CloudStrings.T("Account_Unlimited");
        return CloudUi.Section(CloudStrings.T("Account_CurrentPlan"), P,
            Ui.Text(D1V.Core.Account.AccountPlans.DisplayName(m.Plan), 22, P.Text, D1VTypography.SemiBold),
            Ui.Text(AccountText.SourceLine(m), 13, P.SecondaryText, wrap: true),
            Meter(CloudStrings.T("Account_Projects"), CloudStrings.TF("Account_Of", m.Projects, m.MaxProjects),
                m.MaxProjects > 0 ? (double)m.Projects / m.MaxProjects : null),
            Meter(CloudStrings.T("Account_WorkspaceHours"), hours,
                m.WorkspaceSecondsPerMonth is { } seconds && seconds > 0 ? (double)m.WorkspaceSeconds / seconds : null),
            AccountText.Day(m.PeriodEnd) is { Length: > 0 } reset ? Ui.Text(CloudStrings.TF("Account_Resets", reset), 12, P.SecondaryText, wrap: true) : null,
            Fact(CloudStrings.T("Account_Performance"), AccountText.Profile(plan.WorkspaceProfile)),
            Fact(CloudStrings.T("Account_Storage"), CloudStrings.TF("Account_Gigabytes", plan.WorkspaceStorageGib)),
            m.Source == "subscription" ? Web("Account_ManagePlan", AccountSettingsModel.ManageUrl) : null);
    }

    private UIElement Wallet(WalletBalances w) => Ui.Column(8,
        Fact(CloudStrings.T("Account_TotalBalance"), AccountText.Usd(w.TotalUsd)),
        Fact(CloudStrings.T("Account_PlanCredit"), AccountText.Usd(w.ExpiringUsd)
            + (w.ExpiringUsd > 0 && AccountText.Day(w.ExpiringExpiresAt) is { Length: > 0 } day ? " · " + CloudStrings.TF("Account_Expires", day) : "")),
        Fact(CloudStrings.T("Account_PermanentCredit"), AccountText.Usd(w.NonExpiringUsd)),
        Ui.Text(CloudStrings.T("Account_WalletDetail"), 12, P.SecondaryText, wrap: true),
        Web("Account_AddCredit", AccountSettingsModel.PricingUrl));

    private UIElement Plans(IReadOnlyList<PlanPackage> packages)
    {
        var column = Ui.Column(6);
        foreach (var package in packages.Where(x => x.Plan is not null && !x.ContactOnly).OrderBy(x => x.PriceCents))
            column.Children.Add(Fact(
                D1V.Core.Account.AccountPlans.DisplayName(package.Plan!.Value) + " · " + CloudStrings.T(package.IsYearly ? "Account_Yearly" : "Account_Monthly"),
                AccountText.Usd(package.PriceCents / 100.0)
                    + (package.CreditCents > 0 ? " · " + CloudStrings.TF("Account_IncludesCredit", AccountText.Usd(package.CreditCents / 100.0)) : "")));
        column.Children.Add(Ui.Text(CloudStrings.T("Account_BuyOnWeb"), 12, P.SecondaryText, wrap: true));
        column.Children.Add(Web("Account_SeePlans", AccountSettingsModel.PricingUrl));
        return column;
    }

    private Expander History(string key, string titleKey, Func<UIElement> content)
    {
        var expander = new Expander
        {
            Header = CloudStrings.T(titleKey),
            IsExpanded = _open.Contains(key),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = content(),
        };
        AutomationProperties.SetName(expander, CloudStrings.T(titleKey));
        expander.Expanding += (_, _) => _open.Add(key);
        expander.Collapsed += (_, _) => _open.Remove(key);
        return expander;
    }

    private UIElement Usage()
    {
        var period = new ComboBox();
        foreach (var months in new[] { 3, 6, 12 }) period.Items.Add(new ComboBoxItem { Content = CloudStrings.TF("Account_Months", months), Tag = months });
        period.SelectedItem = period.Items.Cast<ComboBoxItem>().First(i => (int)i.Tag == _model.Months);
        AutomationProperties.SetName(period, CloudStrings.T("Account_Period"));
        period.SelectionChanged += (_, _) =>
        {
            if (period.SelectedItem is ComboBoxItem { Tag: int months } && months != _model.Months) Run(() => _model.LoadUsageAsync(months));
        };
        return Ui.Column(10, period, CloudViews.Remote(_model.Usage, projects =>
        {
            if (projects.Count == 0) return Note("Account_NoUsage");
            var column = Ui.Column(6, Ui.Text(AccountText.Usd(projects.Sum(x => x.CostUsd)), 20, P.Text, D1VTypography.SemiBold),
                Ui.SectionTitle(CloudStrings.T("Account_ByMonth"), P));
            var totals = PlanModel.MonthlyTotals(projects, _model.Months, DateTimeOffset.UtcNow);
            var peak = totals.Max(t => t.CostUsd);
            foreach (var total in totals)
                column.Children.Add(Meter($"{total.Year}-{total.Month:00}", AccountText.Usd(total.CostUsd), peak > 0 ? total.CostUsd / peak : 0));
            column.Children.Add(Ui.SectionTitle(CloudStrings.T("Account_ByProject"), P));
            foreach (var project in projects.OrderByDescending(x => x.CostUsd))
                column.Children.Add(Fact(
                    (project.ProjectName.Length > 0 ? project.ProjectName : project.ProjectId)
                        + (project.Archived ? " · " + CloudStrings.T("Status_Archived") : ""),
                    AccountText.Usd(project.CostUsd) + " · "
                        + CloudStrings.TF("Account_Tokens", AccountText.Tokens(project.InputTokens), AccountText.Tokens(project.OutputTokens))));
            return column;
        }, () => Run(() => _model.LoadUsageAsync(_model.Months))));
    }

    private UIElement Credits(IReadOnlyList<CreditIssuance> items)
    {
        if (items.Count == 0) return Note("Account_NoCredits");
        var column = Ui.Column(6);
        foreach (var item in items)
            column.Children.Add(Fact(AccountText.Credit(item.Kind) + " · " + AccountText.Day(item.IssuedAt),
                (item.AmountUsd >= 0 ? "+" : "") + AccountText.Usd(item.AmountUsd)
                    + (AccountText.Day(item.ExpiresAt) is { Length: > 0 } day ? " · " + CloudStrings.TF("Account_Expires", day) : "")));
        return column;
    }

    private UIElement Orders(IReadOnlyList<OrderItem> items)
    {
        if (items.Count == 0) return Note("Account_NoOrders");
        var column = Ui.Column(6);
        foreach (var item in items)
            column.Children.Add(Fact(AccountText.OrderTitle(item) + " · " + AccountText.Day(item.CreatedAt),
                AccountText.Money(item.PriceCents, item.Currency) + " · " + AccountText.OrderStatus(item.Status)));
        return column;
    }

    private Button Web(string key, Uri url) => Ui.Button(CloudStrings.T(key), (_, _) => Context.Shell.OpenWeb(url), glyph: "\uE8A7");

    private static TextBlock Note(string key) => Ui.Text(CloudStrings.T(key), 13, P.SecondaryText, wrap: true);

    private static UIElement Fact(string name, string value) =>
        Ui.Columns("*,Auto", 12, Ui.Text(name, 13, P.SecondaryText, wrap: true), Ui.Text(value, 13, P.Text, wrap: true, selectable: true));

    private static UIElement Meter(string label, string value, double? fraction)
    {
        var bar = fraction is { } f ? new ProgressBar { Maximum = 1, Value = Math.Clamp(f, 0, 1) } : null;
        if (bar is not null) AutomationProperties.SetName(bar, $"{label} {value}");
        return Ui.Column(3, Fact(label, value), bar);
    }
}
