using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>
/// The shape of a project tab: a notice, a toolbar that stays, and a body rebuilt when the data
/// changes. A tab subscribes and loads in <see cref="Start"/> and lets go in <see cref="Stop"/>.
/// </summary>
public abstract partial class TabPage : UserControl, ICloudPage
{
    private readonly InfoBar _notice = new() { IsOpen = false, Margin = new Thickness(24, 8, 24, 0) };
    private readonly ContentControl _toolbar = new() { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ScrollViewer _scroller = Ui.PageScroller(new Grid());
    private bool _started;

    protected TabPage(CloudContext context)
    {
        Context = context;
        Model = context.Project!;
        Api = new ProjectDetailApi(context.Api, Model.ProjectId);
        IsTabStop = false;
        _toolbar.Margin = new Thickness(24, 12, 24, 0);
        Content = Ui.Rows("Auto,Auto,*", _notice, _toolbar, _scroller);
        Loaded += (_, _) =>
        {
            if (_started) return;
            _started = true;
            Start();
            Render();
        };
        Unloaded += (_, _) =>
        {
            // A move within the tree raises Loaded again without a matching Unloaded order.
            if (!_started || IsLoaded) return;
            _started = false;
            Stop();
        };
    }

    protected CloudContext Context { get; }
    protected ProjectDetailModel Model { get; }
    protected ProjectDetailApi Api { get; }
    protected static D1VPalette P => Ui.Palette;

    protected static string T(string key) => CloudStrings.T("Projects_" + key);
    protected static string TF(string key, params object?[] args) => CloudStrings.TF("Projects_" + key, args);

    protected abstract void Start();
    protected virtual void Stop() { }
    protected abstract UIElement Body();
    public abstract void Refresh();

    protected FrameworkElement? Toolbar
    {
        set => _toolbar.Content = value;
    }

    /// <summary>Rebuilds the body, keeping the scroll position.</summary>
    protected void Render()
    {
        var offset = _scroller.VerticalOffset;
        var body = Body();
        if (body is FrameworkElement element)
        {
            element.MaxWidth = CloudUi.ContentWidth;
            element.Margin = new Thickness(24, 12, 24, 24);
        }
        _scroller.Content = body;
        if (offset > 0) _scroller.ChangeView(null, offset, null, disableAnimation: true);
    }

    protected void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        _notice.Severity = severity;
        _notice.Message = message;
        _notice.IsOpen = true;
    }

    /// <summary>Says how an action went. True when it worked.</summary>
    protected bool Report(ActionResult result, string? success = null)
    {
        if (result.Ok)
        {
            if (success is null) _notice.IsOpen = false;
            else Notify(success);
        }
        else if (result.PlanLimit) AsyncHandler.Run(() => Dialogs.PlanLimitAsync(this, Context));
        else if (result.Error is { } error) Notify(error, InfoBarSeverity.Error);
        return result.Ok;
    }

    protected void Act(Func<Task<ActionResult>> action, string? success = null) =>
        AsyncHandler.Run(async () => Report(await action(), success));

    /// <summary>The body while a loader has nothing to show, else null.</summary>
    protected UIElement? Waiting<T1>(Loader<T1> loader) where T1 : class => loader.Value is not null ? null : loader.State == CloudLoad.Failed
        ? Ui.EmptyState("\uE783", CloudStrings.T("Cloud_LoadFailed"), loader.Error, P, CloudStrings.T("Cloud_TryAgain"), (_, _) => Refresh())
        : Ui.EmptyState("", CloudStrings.T("Cloud_Loading"), null, P, spinner: true);

    protected static TextBlock Note(string text) => Ui.Text(text, 13, P.SecondaryText, wrap: true);

    protected static FrameworkElement Row(UIElement main, params UIElement?[] actions) =>
        Ui.Columns("*,Auto", 12, main, Ui.Row(6, actions));

    protected static FrameworkElement Buttons(params UIElement?[] buttons)
    {
        var row = new WrapPanel();
        foreach (var button in buttons.OfType<FrameworkElement>())
        {
            button.Margin = new Thickness(0, 0, 8, 8);
            row.Children.Add(button);
        }
        return row;
    }

    /// <summary>The page of a service the project does not have yet.</summary>
    protected UIElement Activation(string key, Func<Task> activate, bool working)
    {
        if (working) return Ui.EmptyState("", CloudStrings.T("Cloud_Loading"), null, P, spinner: true);
        return Ui.EmptyState("\uE710", T(key + "_OffTitle"), T(key + "_OffDetail"), P, T(key + "_Activate"), (_, _) => AsyncHandler.Run(activate));
    }
}
