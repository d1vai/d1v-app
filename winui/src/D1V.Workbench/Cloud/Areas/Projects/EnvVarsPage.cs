using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Environment variables by environment. Values stay masked until revealed (EnvVarsView.swift).</summary>
public sealed partial class EnvVarsPage : TabPage
{
    private const string ExampleName = "API_KEY";
    private const string ExampleFile = "API_KEY=…\nDATABASE_URL=…";
    private readonly EnvVarsModel _env;
    private readonly TextBox _search = new() { Width = 220 };

    public EnvVarsPage(CloudContext context) : base(context)
    {
        _env = new EnvVarsModel(Api);
        _search.PlaceholderText = T("Env_Search");
        _search.TextChanged += (_, _) => Render();
        Toolbar = Buttons(
            Ui.Button(T("Env_Add"), (_, _) => AsyncHandler.Run(() => EditAsync(null)), accent: true),
            Ui.Button(T("Env_Import"), (_, _) => AsyncHandler.Run(ImportAsync)),
            Ui.Button(T("Env_Export"), (_, _) => AsyncHandler.Run(ExportAsync)),
            Ui.Button(T("Env_Sync"), (_, _) => AsyncHandler.Run(SyncAsync)),
            _search,
            Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh()));
    }

    protected override void Start()
    {
        _env.List.Changed += Render;
        if (_env.List.Value is null) AsyncHandler.Run(_env.List.LoadAsync);
    }

    protected override void Stop()
    {
        _env.List.Changed -= Render;
        // Leaving the page hides what was revealed.
        _env.Hide();
    }

    public override void Refresh() => AsyncHandler.Run(_env.ReloadAsync);

    protected override UIElement Body()
    {
        if (Waiting(_env.List) is { } waiting) return waiting;
        var lists = _env.List.Value!;
        return Ui.Column(16,
            _env.List.Error is { } error ? CloudUi.Notice(error, InfoBarSeverity.Warning) : null,
            Section(T("Env_Development"), lists.Dev, T("Env_NoneDev")),
            Section(T("Env_Production"), lists.Prod, T("Env_NoneProd")));
    }

    private FrameworkElement Section(string title, IReadOnlyList<ProjectEnvVar> variables, string empty)
    {
        var needle = _search.Text.Trim();
        var visible = variables.Where(v => needle.Length == 0 || v.Key.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || (v.Summary ?? "").Contains(needle, StringComparison.CurrentCultureIgnoreCase)).ToList();
        var rows = visible.Select(Entry).Cast<UIElement?>().ToList();
        if (variables.Count == 0) rows.Add(Note(empty));
        else if (visible.Count == 0) rows.Add(Note(T("Env_NoMatch")));
        return CloudUi.Section($"{title} ({variables.Count})", P, [.. rows]);
    }

    private UIElement Entry(ProjectEnvVar v)
    {
        var revealed = _env.IsRevealed(v);
        var main = Ui.Column(2,
            Ui.Text(v.IsPlatformManaged || v.IsLocked ? $"{v.Key}  🔒" : v.Key, 13, P.Text, D1VTypography.Medium, mono: true, wrap: true),
            Ui.Text(_env.Display(v), 12, P.SecondaryText, mono: true, wrap: true, maxLines: revealed ? 6 : 1, selectable: revealed),
            string.IsNullOrEmpty(v.Summary) ? null : Ui.Text(v.Summary, 12, P.TertiaryText, wrap: true, maxLines: 2));
        var reveal = Ui.IconButton(revealed ? "\uED1A" : "\uE7B3", $"{T(revealed ? "Env_Hide" : "Env_Show")} {v.Key}", P, (_, _) => AsyncHandler.Run(async () =>
        {
            var toggle = _env.ToggleRevealAsync(v);
            Render();
            Report(await toggle);
            Render();
        }));
        var menu = new MenuFlyout();
        menu.Items.Add(Ui.MenuItem(T("Env_CopyName"), Glyph.Copy, () => Ui.CopyText(v.Key)));
        if (v.Scope == EnvScope.Dev)
            menu.Items.Add(Ui.MenuItem(T("Env_CopyValue"), Glyph.Copy, () => AsyncHandler.Run(async () =>
            {
                if (await _env.ValueAsync(v) is { } value) Ui.CopyText(value);
                else Notify(T("Env_NoValue"), InfoBarSeverity.Warning);
            })));
        if (v.CanEdit)
        {
            menu.Items.Add(Ui.MenuItem(T("Edit"), "\uE70F", () => AsyncHandler.Run(() => EditAsync(v))));
            menu.Items.Add(Ui.MenuItem(T("Delete"), "\uE74D", () => AsyncHandler.Run(() => DeleteAsync(v))));
        }
        var more = Ui.IconButton("\uE712", $"{T("More")} {v.Key}", P);
        more.Flyout = menu;
        return Row(main, reveal, more);
    }

    private async Task DeleteAsync(ProjectEnvVar v)
    {
        if (!await Dialogs.ConfirmAsync(this, TF("Env_DeleteConfirm", v.Key), T(v.Scope == EnvScope.Prod ? "Env_DeleteProd" : "Env_DeleteDev"), T("Delete")))
            return;
        Report(await _env.DeleteAsync(v), T("Deleted"));
    }

    private async Task EditAsync(ProjectEnvVar? existing)
    {
        var scope = new ComboBox { Header = T("Env_Environment"), Items = { T("Env_Development"), T("Env_Production") }, SelectedIndex = 0, MinWidth = 200 };
        var key = new TextBox { Header = T("Env_Name"), PlaceholderText = ExampleName, Text = existing?.Key ?? "", IsEnabled = existing is null };
        key.TextChanged += (_, _) =>
        {
            var clean = EnvVarsModel.CleanKey(key.Text);
            if (clean == key.Text) return;
            var caret = key.SelectionStart;
            key.Text = clean;
            key.SelectionStart = caret;
        };
        // Masked by default; "Show value" swaps in a multi-line box.
        var value = "";
        var hint = existing is null ? T("Env_Value") : T("Env_KeepValue");
        var hidden = new PasswordBox { Header = T("Env_Value"), PlaceholderText = hint, PasswordRevealMode = PasswordRevealMode.Hidden };
        var shown = new TextBox { Header = T("Env_Value"), PlaceholderText = hint, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 140, Visibility = Visibility.Collapsed };
        var show = new CheckBox { Content = T("Env_ShowValue") };
        var syncing = false;
        hidden.PasswordChanged += (_, _) => { if (!syncing) value = hidden.Password; };
        shown.TextChanged += (_, _) => { if (!syncing) value = shown.Text.ReplaceLineEndings("\n"); };
        void Swap(bool visible)
        {
            syncing = true;
            // A password box drops line breaks: it only ever displays the value, "value" keeps it.
            if (visible) shown.Text = value;
            else hidden.Password = value;
            syncing = false;
            shown.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            hidden.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        }
        show.Checked += (_, _) => Swap(true);
        show.Unchecked += (_, _) => Swap(false);
        var summary = new TextBox { Header = T("Env_Description"), Text = existing?.Summary ?? "" };
        var sensitive = new CheckBox { Content = T("Env_Sensitive"), IsChecked = existing?.IsSensitive ?? true };
        var form = Ui.Column(10, existing is null ? scope : null, key, hidden, shown, show, summary, sensitive);
        async Task<string?> Submit()
        {
            if (!EnvVarsModel.CanSave(existing is null, key.Text, value)) return T("Env_Invalid");
            var result = await _env.SaveAsync(existing, scope.SelectedIndex == 1 ? EnvScope.Prod : EnvScope.Dev, key.Text, value,
                summary.Text, sensitive.IsChecked == true);
            return result.Ok ? null : result.Error ?? "";
        }
        if (await Dialogs.FormAsync(this, T(existing is null ? "Env_Add" : "Env_EditTitle"), form, T("Save"), Submit)) Notify(T("Saved"));
    }

    private async Task ImportAsync()
    {
        var content = new TextBox
        {
            Header = T("Env_Paste"), PlaceholderText = ExampleFile, AcceptsReturn = true, Height = 180,
            FontFamily = D1VTypography.Code, IsSpellCheckEnabled = false,
        };
        var found = Ui.Text("", 12, P.SecondaryText);
        content.TextChanged += (_, _) => found.Text = TF("Env_Found", Core.Options.DotEnv.Parse(content.Text).Count);
        var scope = new ComboBox { Header = T("Env_Environment"), Items = { T("Env_Development"), T("Env_Production") }, SelectedIndex = 0, MinWidth = 200 };
        var overwrite = new CheckBox { Content = T("Env_Overwrite") };
        EnvImportResult? counts = null;
        async Task<string?> Submit()
        {
            if (Core.Options.DotEnv.Parse(content.Text).Count == 0) return T("Env_NothingFound");
            var (result, imported) = await _env.ImportAsync(scope.SelectedIndex == 1 ? EnvScope.Prod : EnvScope.Dev,
                content.Text.ReplaceLineEndings("\n"), overwrite.IsChecked == true);
            counts = imported;
            return result.Ok ? null : result.Error ?? "";
        }
        if (await Dialogs.FormAsync(this, T("Env_Import"), Ui.Column(10, content, found, scope, overwrite), T("Env_ImportButton"), Submit)
            && counts is { } c) Notify(TF("Env_Imported", c.Created, c.Updated, c.Skipped));
    }

    /// <summary>Development values as .env text; masked until shown, copying gives the real text.</summary>
    private async Task ExportAsync()
    {
        EnvExport? export = null;
        if (!Report(await ActionResult.RunAsync(async () => export = await Api.ExportEnvAsync()))) return;
        var content = export!.Content;
        var masked = string.Join("\n", Core.Options.DotEnv.Parse(content).Select(e => $"{e.Key}={SecretText.Mask}"));
        var text = new TextBox { Text = masked, IsReadOnly = true, AcceptsReturn = true, FontFamily = D1VTypography.Code, Height = 260 };
        var show = new CheckBox { Content = T("Env_ShowValues") };
        show.Checked += (_, _) => text.Text = content;
        show.Unchecked += (_, _) => text.Text = masked;
        var form = Ui.Column(10, text, show, Note(T("Env_ExportWarning")));
        if (await Dialogs.FormAsync(this, export.Filename, form, T("Env_Copy"), () => Task.FromResult<string?>(null)))
        {
            Ui.CopyText(content);
            Notify(T("Copied"));
        }
    }

    private async Task SyncAsync()
    {
        var upToDate = false;
        if (Report(await ActionResult.RunAsync(async () => upToDate = await Api.SyncEnvToHostingAsync())))
            Notify(T(upToDate ? "Env_UpToDate" : "Env_SyncStarted"));
    }
}
