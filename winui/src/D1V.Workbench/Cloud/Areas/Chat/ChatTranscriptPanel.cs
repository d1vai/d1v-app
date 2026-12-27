using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Chat;

/// <summary>
/// The message list. Rows that did not change keep their elements. It follows the bottom while a
/// reply streams unless the reader scrolled up; then a "jump to latest" button appears.
/// </summary>
internal sealed partial class ChatTranscriptPanel : UserControl
{
    private const double ColumnWidth = 760;

    private readonly ChatSessionModel _model;
    private readonly ChatRowViews _views;
    private readonly StackPanel _rows = new() { Spacing = 14 };
    private readonly Button _earlier;
    private readonly ProgressRing _working = new() { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ScrollViewer _scroller;
    private readonly Button _jump;
    private readonly List<(ChatRow Row, FrameworkElement Element)> _shown = [];
    private bool _pinned = true;
    /// <summary>The distance from the end to keep once older messages are in.</summary>
    private double? _keepFromEnd;

    public ChatTranscriptPanel(ChatSessionModel model, Action<string?> openPreview)
    {
        _model = model;
        _views = new ChatRowViews(model, openPreview);
        IsTabStop = false;
        var p = Ui.Palette;
        _earlier = Ui.Button(CloudStrings.T("Chat_Earlier"), (_, _) =>
        {
            _keepFromEnd = _scroller!.ScrollableHeight - _scroller.VerticalOffset;
            _pinned = false;
            D1V.Controls.AsyncHandler.Run(_model.LoadMoreHistoryAsync);
        });
        _earlier.HorizontalAlignment = HorizontalAlignment.Center;
        var column = Ui.Column(14, _earlier, _rows, _working);
        column.MaxWidth = ColumnWidth;
        column.Padding = new Thickness(24, 12, 24, 12);
        _scroller = Ui.PageScroller(column);
        _jump = new Button
        {
            Content = new FontIcon { Glyph = "\uE74B", FontSize = 14 },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 8),
            CornerRadius = new CornerRadius(18),
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            Visibility = Visibility.Collapsed,
        };
        Ui.Help(_jump, CloudStrings.T("Chat_Jump"));
        _jump.Click += (_, _) => { _pinned = true; ScrollToEnd(); };
        var grid = new Grid();
        grid.Children.Add(_scroller);
        grid.Children.Add(_jump);
        Content = grid;
        AutomationProperties.SetName(_scroller, CloudStrings.T("Chat_Message"));

        _scroller.ViewChanged += (_, _) =>
        {
            _pinned = _scroller.ScrollableHeight - _scroller.VerticalOffset < 60;
            _jump.Visibility = _pinned ? Visibility.Collapsed : Visibility.Visible;
        };
        column.SizeChanged += (_, _) => Follow();
        _scroller.SizeChanged += (_, _) => Follow();
    }

    private void Follow()
    {
        if (_keepFromEnd is { } fromEnd && !_model.IsLoadingMore)
        {
            _keepFromEnd = null;
            _scroller.UpdateLayout();
            _scroller.ChangeView(null, Math.Max(0, _scroller.ScrollableHeight - fromEnd), null, true);
        }
        else if (_pinned) ScrollToEnd();
    }

    private void ScrollToEnd()
    {
        _scroller.UpdateLayout();
        _scroller.ChangeView(null, _scroller.ScrollableHeight, null, true);
    }

    public void Update()
    {
        _earlier.Visibility = _model.HasMoreHistory ? Visibility.Visible : Visibility.Collapsed;
        _earlier.IsEnabled = !_model.IsLoadingMore;
        _working.IsActive = _model.IsRunning;
        _working.Visibility = _model.IsRunning ? Visibility.Visible : Visibility.Collapsed;

        var rows = ChatRows.From(_model.Messages);
        var old = new Dictionary<string, (ChatRow Row, FrameworkElement Element)>(StringComparer.Ordinal);
        foreach (var shown in _shown) old.TryAdd(shown.Row.Id, shown);
        var next = new List<(ChatRow, FrameworkElement)>(rows.Count);
        foreach (var row in rows)
        {
            if (old.Remove(row.Id, out var was))
                next.Add((row, was.Row.Equals(row) ? was.Element : _views.Update(was.Element, row)));
            else next.Add((row, _views.Create(row)));
        }
        // Moves only what differs, so unchanged rows keep their state and selection.
        for (var i = 0; i < next.Count; i++)
        {
            var element = next[i].Item2;
            if (i < _rows.Children.Count && ReferenceEquals(_rows.Children[i], element)) continue;
            var at = _rows.Children.IndexOf(element);
            if (at >= 0) _rows.Children.RemoveAt(at);
            _rows.Children.Insert(Math.Min(i, _rows.Children.Count), element);
        }
        while (_rows.Children.Count > next.Count) _rows.Children.RemoveAt(_rows.Children.Count - 1);
        _shown.Clear();
        _shown.AddRange(next);
    }
}
