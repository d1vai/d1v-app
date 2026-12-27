using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Tables, branches, usage and rows of the project's database (DatabaseView.swift).</summary>
public sealed partial class DatabasePage : TabPage
{
    private const int PageSize = 50;
    private const string Null = "NULL";

    private sealed record Overview(IReadOnlyList<DatabaseTable> Tables, IReadOnlyList<DatabaseBranch> Branches);

    private readonly Loader<Overview> _overview;
    private readonly ComboBox _scopePicker = new() { MinWidth = 160 };
    private EnvScope _scope = EnvScope.Dev;
    private DatabaseTable? _table;
    private Loader<IReadOnlyList<DatabaseRow>>? _rows;
    private DatabaseUsage? _usage;
    private int _offset;
    private bool _showSecrets, _activating, _hadDatabase;

    public DatabasePage(CloudContext context) : base(context)
    {
        _overview = new Loader<Overview>(LoadOverviewAsync);
        _scopePicker.Items.Add(T("Env_Development"));
        _scopePicker.Items.Add(T("Env_Production"));
        _scopePicker.SelectedIndex = 0;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_scopePicker, T("Env_Environment"));
        _scopePicker.SelectionChanged += (_, _) =>
        {
            _scope = _scopePicker.SelectedIndex == 1 ? EnvScope.Prod : EnvScope.Dev;
            _table = null;
            _rows = null;
            AsyncHandler.Run(_overview.ReloadAsync);
        };
        Toolbar = Buttons(_scopePicker, Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh()));
    }

    private async Task<Overview> LoadOverviewAsync()
    {
        var scope = _scope;
        var tables = await Api.TablesAsync(scope);
        IReadOnlyList<DatabaseBranch> branches = [];
        // A database without branches still shows its tables.
        await ActionResult.RunAsync(() => BranchesAsync());
        return new Overview(tables, branches);

        async Task BranchesAsync() => branches = await Api.DatabaseBranchesAsync(scope);
    }

    protected override void Start()
    {
        _overview.Changed += Render;
        Model.PropertyChanged += OnModel;
        Load();
    }

    protected override void Stop()
    {
        _overview.Changed -= Render;
        Model.PropertyChanged -= OnModel;
        _showSecrets = false;
    }

    private void Load()
    {
        _hadDatabase = Model.Project?.HasDatabase == true;
        if (!_hadDatabase || _overview.Value is not null) return;
        AsyncHandler.Run(_overview.LoadAsync);
        AsyncHandler.Run(async () =>
        {
            await ActionResult.RunAsync(async () => _usage = await Api.DatabaseUsageAsync());
            Render();
        });
    }

    private void OnModel(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_hadDatabase == (Model.Project?.HasDatabase == true)) return;
        Load();
        Render();
    }

    public override void Refresh() => AsyncHandler.Run(_rows is { } rows ? rows.LoadAsync : _overview.LoadAsync);

    protected override UIElement Body()
    {
        _scopePicker.Visibility = Model.Project?.HasDatabase == true ? Visibility.Visible : Visibility.Collapsed;
        if (Model.Project?.HasDatabase != true) return Activation("Db", ActivateAsync, _activating);
        if (_table is { } table) return Rows(table);
        if (Waiting(_overview) is { } waiting) return waiting;
        var data = _overview.Value!;
        var tables = data.Tables.Select(t => (UIElement?)Row(
            Ui.Column(2,
                Ui.Text(t.Schema == "public" ? t.Name : t.Id, 13, P.Text, D1VTypography.Medium, mono: true),
                Ui.Text(string.Join(" · ", new[]
                {
                    TF("Db_Columns", t.Columns.Count), t.RowCount is { } n ? TF("Db_RowCount", n) : null, t.IsView ? T("Db_View") : null,
                }.Where(s => s is not null)), 12, P.SecondaryText)),
            Ui.Button(T("Open"), (_, _) => Open(t)))).ToList();
        if (tables.Count == 0) tables.Add(Note(T("Db_NoTables")));
        return Ui.Column(16,
            CloudUi.Section(T("Db_Tables"), P, [.. tables]),
            data.Branches.Count == 0 ? null : CloudUi.Section(T("Db_Branches"), P,
                [.. data.Branches.Select(b => (UIElement?)Ui.Text(b.IsPrimary ? $"{b.Name}  ({T("Db_Primary")})" : b.Name, 13, P.Text, wrap: true))]),
            _usage is { } usage ? CloudUi.Section(T("Db_Usage"), P,
                Note($"{T("Db_Compute")}: {TimeSpan.FromSeconds(usage.ComputeSeconds):hh\\:mm\\:ss}"),
                Note($"{T("Db_Transfer")}: {usage.TransferBytes / 1_048_576:N1} MB")) : null,
            CloudUi.Section(T("Db_Migrations"), P, Note(T("Db_MigrationsDetail")),
                Ui.Button(CloudStrings.T("Cloud_OpenOnWeb"), (_, _) => Context.Shell.OpenWeb(CloudLinks.ProjectPage(Model.ProjectId, "database")))));
    }

    private async Task ActivateAsync()
    {
        if (_activating) return;
        _activating = true;
        Render();
        var result = await ActionResult.RunAsync(() => Api.ActivateDatabaseAsync());
        _activating = false;
        if (Report(result)) await Model.LoadAsync();
        Render();
    }

    // MARK: Rows

    private void Open(DatabaseTable table)
    {
        _table = table;
        _offset = 0;
        _showSecrets = false;
        var scope = _scope;
        var rows = _rows = new Loader<IReadOnlyList<DatabaseRow>>(() => Api.RowsAsync(table, scope, PageSize, _offset));
        rows.Changed += () => { if (_rows == rows) Render(); };
        Render();
        AsyncHandler.Run(rows.LoadAsync);
    }

    private static IReadOnlyList<DatabaseColumn> Columns(DatabaseTable table, IReadOnlyList<DatabaseRow> rows) =>
        table.Columns.Count > 0 ? table.Columns : rows.FirstOrDefault()?.Values.Keys.Order().Select(n => new DatabaseColumn(n)).ToList() ?? [];

    private UIElement Rows(DatabaseTable table)
    {
        var loader = _rows!;
        var back = Ui.Button(CloudStrings.T("Cloud_Back"), (_, _) =>
        {
            _table = null;
            _rows = null;
            Render();
        });
        var secrets = new CheckBox { Content = T("Db_ShowSecrets"), IsChecked = _showSecrets };
        secrets.Checked += (_, _) => { _showSecrets = true; Render(); };
        secrets.Unchecked += (_, _) => { _showSecrets = false; Render(); };
        var list = loader.Value ?? [];
        var columns = Columns(table, list);
        var environment = T(_scope == EnvScope.Dev ? "Env_Development" : "Env_Production");
        var where = $"{table.Id} · {environment}";
        var column = Ui.Column(10,
            Buttons(back,
                table.IsView || columns.Count == 0 ? null : Ui.Button(T("Db_AddRow"), (_, _) => AsyncHandler.Run(() => EditAsync(table, columns, null))),
                secrets),
            Ui.Text(where, D1VTypography.RowTitle, P.Text, D1VTypography.Medium, wrap: true));
        if (Waiting(loader) is { } waiting)
        {
            column.Children.Add(waiting);
            return column;
        }
        if (loader.Error is { } error) column.Children.Add(CloudUi.Notice(error, InfoBarSeverity.Warning));
        if (list.Count == 0) column.Children.Add(Note(T(_offset == 0 ? "Db_NoRows" : "Db_NoMoreRows")));
        else column.Children.Add(Grid(table, columns, list));
        var previous = Ui.Button(T("Db_Previous"), (_, _) => Page(-PageSize));
        previous.IsEnabled = _offset > 0 && !loader.IsLoading;
        var next = Ui.Button(T("Db_Next"), (_, _) => Page(PageSize));
        next.IsEnabled = list.Count >= PageSize && !loader.IsLoading;
        column.Children.Add(Ui.Row(12, previous, list.Count > 0 ? Note(TF("Db_Range", _offset + 1, _offset + list.Count)) : null, next));
        return column;
    }

    private void Page(int delta)
    {
        _offset = Math.Max(0, _offset + delta);
        AsyncHandler.Run(_rows!.ReloadAsync);
    }

    private UIElement Grid(DatabaseTable table, IReadOnlyList<DatabaseColumn> columns, IReadOnlyList<DatabaseRow> rows)
    {
        const double Width = 160;
        StackPanel Line(IEnumerable<UIElement> cells, UIElement lead)
        {
            var line = Ui.Row(8, lead);
            foreach (var cell in cells) line.Children.Add(cell);
            return line;
        }
        FrameworkElement Cell(UIElement child) => new Border { Width = Width, Child = child };
        var grid = Ui.Column(4, Line(columns.Select(c => Cell(Ui.Column(1,
            Ui.Text(table.PrimaryKey.Contains(c.Name) ? "🔑 " + c.Name : c.Name, 12, P.Text, D1VTypography.Medium, maxLines: 1),
            Ui.Text(c.DataType, 11, P.TertiaryText, maxLines: 1)))), new Border { Width = 32 }));
        foreach (var row in rows)
        {
            var menu = new MenuFlyout();
            if (!table.IsView) menu.Items.Add(Ui.MenuItem(T("Edit"), "\uE70F", () => AsyncHandler.Run(() => EditAsync(table, columns, row))));
            menu.Items.Add(Ui.MenuItem(T("Db_CopyJson"), Glyph.Copy, () => Ui.CopyText(row.ToJson())));
            if (!table.IsView) menu.Items.Add(Ui.MenuItem(T("Delete"), "\uE74D", () => AsyncHandler.Run(() => DeleteAsync(table, row))));
            var more = Ui.IconButton("\uE712", T("More"), P);
            more.Flyout = menu;
            grid.Children.Add(Line(columns.Select(c =>
            {
                var text = row.Text(c.Name);
                var secret = text is not null && SecretText.Looks(c.Name, text) && !_showSecrets;
                return Cell(Ui.Text(text is null ? Null : secret ? SecretText.Mask : text.ReplaceLineEndings(" "), 12,
                    text is null ? P.TertiaryText : P.Text, mono: true, maxLines: 1, selectable: !secret && text is not null));
            }), more));
        }
        return new ScrollViewer
        {
            Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled,
        };
    }

    private async Task DeleteAsync(DatabaseTable table, DatabaseRow row)
    {
        var where = row.Identity(table);
        if (where.Count == 0)
        {
            Notify(T("Db_NoIdentity"), InfoBarSeverity.Error);
            return;
        }
        var scope = _scope;
        if (!await Dialogs.ConfirmAsync(this, T("Db_DeleteConfirm"), T(scope == EnvScope.Prod ? "Db_DeleteProd" : "Db_DeleteDev"), T("Delete"))) return;
        if (Report(await ActionResult.RunAsync(() => Api.DeleteRowAsync(table, scope, where)), T("Deleted")) && _rows is { } rows)
            await rows.LoadAsync();
    }

    private async Task EditAsync(DatabaseTable table, IReadOnlyList<DatabaseColumn> columns, DatabaseRow? row)
    {
        var scope = _scope;
        var draft = new RowDraft(columns, row);
        var form = Ui.Column(10, scope == EnvScope.Prod ? CloudUi.Notice(T("Db_ProdWarning"), InfoBarSeverity.Warning) : null);
        foreach (var column in columns)
        {
            var name = column.Name;
            var header = $"{name}  ({column.DataType})";
            var start = draft.Fields[name];
            void Set(string text) => draft.Fields[name] = draft.Fields[name] with { Text = text };
            Control input;
            if (column.Kind == DatabaseKind.Boolean)
            {
                var box = new ComboBox { Header = header, Items = { "", "true", "false" }, MinWidth = 200 };
                box.SelectedItem = start.Text is "true" or "false" ? start.Text : "";
                box.SelectionChanged += (_, _) => Set(box.SelectedItem as string ?? "");
                input = box;
            }
            else if (SecretText.Looks(name, start.Text.Length > 0 ? start.Text : "-"))
            {
                var box = new PasswordBox { Header = header, Password = start.Text, PasswordRevealMode = PasswordRevealMode.Peek };
                box.PasswordChanged += (_, _) => Set(box.Password);
                input = box;
            }
            else
            {
                var box = new TextBox
                {
                    Header = header, Text = start.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120,
                    PlaceholderText = row is null && (column.HasDefault || column.IsNullable) ? T("Db_Automatic") : "",
                };
                // The box reports its own line breaks as CR: an untouched value stays unchanged.
                var shown = box.Text;
                box.TextChanged += (_, _) => { if (box.Text != shown) Set(box.Text.ReplaceLineEndings("\n")); };
                input = box;
            }
            input.IsEnabled = !start.IsNull;
            var group = Ui.Column(2, input);
            if (column.IsNullable)
            {
                var isNull = new CheckBox { Content = Null, IsChecked = start.IsNull };
                void SetNull(bool value)
                {
                    draft.Fields[name] = draft.Fields[name] with { IsNull = value };
                    input.IsEnabled = !value;
                }
                isNull.Checked += (_, _) => SetNull(true);
                isNull.Unchecked += (_, _) => SetNull(false);
                group.Children.Add(isNull);
            }
            form.Children.Add(group);
        }
        async Task<string?> Submit()
        {
            if (!(row is null ? draft.TryInsert(out var values, out var invalid) : draft.TryUpdate(out values, out invalid)))
                return TF("Db_Invalid", invalid!.Name, invalid.DataType);
            if (row is not null && values.Count == 0) return null;
            var where = row?.Identity(table);
            if (where is { Count: 0 }) return T("Db_NoIdentity");
            var result = await ActionResult.RunAsync(() => row is null ? Api.InsertRowAsync(table, scope, values) : Api.UpdateRowAsync(table, scope, where!, values));
            return result.Ok ? null : result.Error ?? "";
        }
        var saved = await Dialogs.FormAsync(this, T(row is null ? "Db_AddRow" : "Db_EditRow"), form, T("Save"), Submit);
        if (saved && _rows is { } rows)
        {
            Notify(T("Saved"));
            await rows.LoadAsync();
        }
    }
}
