using System.Globalization;
using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Payments at a glance (PaymentsView): revenue, products and transactions. Read only.</summary>
public sealed partial class PaymentsPage : TabPage
{
    private readonly Loader<PayOverview> _data;
    private bool _activating, _enabled;

    public PaymentsPage(CloudContext context) : base(context)
    {
        _data = new Loader<PayOverview>(() => Api.PaymentsAsync());
        Toolbar = Buttons(Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh()),
            Ui.Button(T("Pay_Manage"), (_, _) => Context.Shell.OpenWeb(CloudLinks.ProjectPage(Model.ProjectId, "payment"))));
    }

    protected override void Start()
    {
        _data.Changed += Render;
        Model.PropertyChanged += OnModel;
        _enabled = Model.Project?.HasPayments == true;
        if (_data.Value is null) Refresh();
    }

    protected override void Stop()
    {
        _data.Changed -= Render;
        Model.PropertyChanged -= OnModel;
    }

    private void OnModel(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_enabled == (Model.Project?.HasPayments == true)) return;
        _enabled = !_enabled;
        Refresh();
        Render();
    }

    public override void Refresh()
    {
        if (_enabled) AsyncHandler.Run(_data.LoadAsync);
    }

    protected override UIElement Body()
    {
        if (!_enabled) return Activation("Pay", ActivateAsync, _activating);
        if (Waiting(_data) is { } waiting) return waiting;
        var data = _data.Value!;
        static string Money(double amount, string currency) => $"{amount.ToString("N2", CultureInfo.CurrentCulture)} {currency}";
        var products = data.Products.Select(p => (UIElement?)Row(
            Ui.Text(p.Active ? p.Name : $"{p.Name}  ({T("Pay_Inactive")})", 13, P.Text, wrap: true),
            Ui.Text(p.Amount is { } a ? Money(a, p.Currency) + (p.Interval is { } i ? $" / {i}" : "") : "", 13, P.SecondaryText))).ToList();
        if (products.Count == 0) products.Add(Note(T("Pay_NoProducts")));
        var transactions = data.Transactions.Take(50).Select(t => (UIElement?)Row(
            Ui.Column(2, Ui.Text(t.Product ?? t.Id, 13, P.Text, maxLines: 1),
                Ui.Text(string.Join(" · ", new[] { t.CustomerEmail, t.Status, CloudDates.Parse(t.CreatedAt) is { } d ? ProjectText.Date(d) : null }
                    .Where(s => !string.IsNullOrEmpty(s))), 12, P.SecondaryText)),
            Ui.Text(Money(t.Amount, t.Currency), 13, P.Text))).ToList();
        if (transactions.Count == 0) transactions.Add(Note(T("Pay_NoTransactions")));
        return Ui.Column(16,
            data.Revenue is { } revenue ? Ui.Column(2, Note(T("Pay_Revenue")), Ui.Text(revenue.ToString("N2", CultureInfo.CurrentCulture), 22, P.Text, D1VTypography.Medium)) : null,
            data.ActiveUsers is { } users ? Note(TF("Pay_ActiveUsers", users)) : null,
            CloudUi.Section(T("Pay_Products"), P, [.. products]),
            CloudUi.Section(T("Pay_Transactions"), P, [.. transactions]));
    }

    private async Task ActivateAsync()
    {
        if (_activating) return;
        _activating = true;
        Render();
        var result = await ActionResult.RunAsync(() => Api.ActivatePaymentsAsync());
        _activating = false;
        if (Report(result)) await Model.LoadAsync();
        Render();
    }
}
