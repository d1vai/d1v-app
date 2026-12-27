using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Visitor figures, a page-view trend and the top pages, referrers and countries (AnalyticsView.swift).</summary>
public sealed partial class AnalyticsPage : TabPage
{
    private readonly Loader<AnalyticsSnapshot> _data;
    private readonly ComboBox _range = new() { MinWidth = 140 };
    private bool _activating, _enabled;

    public AnalyticsPage(CloudContext context) : base(context)
    {
        foreach (var range in Enum.GetValues<AnalyticsRange>()) _range.Items.Add(T("Analytics_" + range));
        _range.SelectedIndex = (int)AnalyticsRange.Week;
        _data = new Loader<AnalyticsSnapshot>(() => Api.AnalyticsAsync((AnalyticsRange)_range.SelectedIndex, DateTimeOffset.UtcNow, IanaTimeZone()));
        _range.SelectionChanged += (_, _) => AsyncHandler.Run(_data.LoadAsync);
        Toolbar = Buttons(_range, Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh()));
    }

    private static string IanaTimeZone()
    {
        var zone = TimeZoneInfo.Local;
        return zone.HasIanaId ? zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var id) ? id : "UTC";
    }

    protected override void Start()
    {
        _data.Changed += Render;
        Model.PropertyChanged += OnModel;
        _enabled = Model.Project?.HasAnalytics == true;
        if (_enabled) Refresh();
    }

    protected override void Stop()
    {
        _data.Changed -= Render;
        Model.PropertyChanged -= OnModel;
    }

    private void OnModel(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_enabled == (Model.Project?.HasAnalytics == true)) return;
        _enabled = !_enabled;
        if (_enabled) Refresh();
        Render();
    }

    public override void Refresh()
    {
        if (_enabled) AsyncHandler.Run(_data.LoadAsync);
    }

    protected override UIElement Body()
    {
        if (!_enabled) return Activation("Analytics", ActivateAsync, _activating);
        if (Waiting(_data) is { } waiting) return waiting;
        var data = _data.Value!;
        FrameworkElement Tile(string key, string value) => Ui.Card(Ui.Column(2, Note(T(key)), Ui.Text(value, 22, P.Text, D1VTypography.Medium)), P);
        return Ui.Column(16,
            _data.Error is { } error ? CloudUi.Notice(error, InfoBarSeverity.Warning) : null,
            Buttons(Tile("Analytics_Online", data.Online?.ToString("N0") ?? "–"), Tile("Analytics_Views", data.TotalPageviews.ToString("N0")),
                Tile("Analytics_Visits", data.TotalVisits.ToString("N0"))),
            CloudUi.Section(T("Analytics_Views"), P, Trend(data.Pageviews)),
            Breakdown("Analytics_Pages", data.Pages, "/"),
            Breakdown("Analytics_Referrers", data.Referrers, T("Analytics_Direct")),
            Breakdown("Analytics_Countries", data.Countries, T("Analytics_Unknown")));
    }

    private static UIElement Trend(IReadOnlyList<AnalyticsPoint> points)
    {
        if (points.Count == 0) return Note(T("Analytics_NoVisits"));
        var top = Math.Max(1, points.Max(p => p.Value));
        var bars = new Grid { ColumnSpacing = 1, Height = 140 };
        for (var i = 0; i < points.Count; i++)
        {
            bars.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var bar = new Border { Height = Math.Max(1, 140 * points[i].Value / top), Background = P.Link, VerticalAlignment = VerticalAlignment.Bottom };
            ToolTipService.SetToolTip(bar, $"{points[i].Label}: {points[i].Value:N0}");
            Grid.SetColumn(bar, i);
            bars.Children.Add(bar);
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(bars, $"{T("Analytics_Views")}: {points.Sum(p => p.Value):N0}");
        return bars;
    }

    private static UIElement Breakdown(string key, IReadOnlyList<AnalyticsPoint> points, string empty)
    {
        var rows = points.Select(p => (UIElement?)Row(Ui.Text(p.Label.Length == 0 ? empty : p.Label, 13, P.Text, maxLines: 1),
            Ui.Text(p.Value.ToString("N0"), 13, P.SecondaryText))).ToList();
        if (rows.Count == 0) rows.Add(Note(T("Analytics_NoData")));
        return CloudUi.Section(T(key), P, [.. rows]);
    }

    private async Task ActivateAsync()
    {
        if (_activating) return;
        _activating = true;
        Render();
        var result = await ActionResult.RunAsync(() => Api.EnableAnalyticsAsync());
        _activating = false;
        if (Report(result)) await Model.LoadAsync();
        Render();
    }
}
